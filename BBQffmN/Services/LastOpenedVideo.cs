using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Ffm.Services
{
    /// <summary>
    /// 找「播放器此刻正在播放 / 打开的那个视频文件」—— 给「处理文件」标题上的小图标一键载入。
    ///
    /// ⛔ 为什么不看历史记录：播放器开了「无痕 / 退出清播放记录」后，任何历史都会被清掉。
    ///    实测（迅雷影音）：MediaDb 的 PlayList 表 0 行、连原始字节里都搜不到 ".mp4"；
    ///    Windows 的「最近使用的文件」与跳转列表也是空的。翻历史只能翻到**很久以前**的旧文件，
    ///    这正是上一版方案的问题（去问文件对话框 MRU，拿回来的是老早之前的文件）。
    ///
    /// ✅ 做法改为**直接问播放器进程**：枚举播放器进程的句柄，把其中的文件句柄还原成路径，
    ///    挑出视频文件 —— 这就是「用户最后打开 / 正在看的那一个」，与是否无痕完全无关。
    ///    · 纯读取：只枚举句柄 + 只查询路径；不注入、不改命令行、不启动任何进程、不写任何键。
    ///    · 不需要管理员权限（同用户进程；打不开的进程直接跳过）。
    ///    · 全程 try/catch，任何失败都降级到下一个来源，绝不抛出、绝不阻塞 UI。
    ///
    /// 来源优先级（第一个“文件确实存在”的命中就返回）：
    ///   ① 播放器进程**当前打开着**的视频文件（句柄枚举）—— 主来源，最准。
    ///   ② <c>%APPDATA%\Microsoft\Windows\Recent\*.lnk</c> —— 外壳级「最近使用的文件」；
    ///      仅当 .lnk 在 <see cref="RecentFreshHours"/> 小时内改过才采纳（更久一律当过期），
    ///      避免又载入一个「老早以前」的文件。
    /// </summary>
    internal static class LastOpenedVideo
    {
        // ── 结果 ──────────────────────────────────────────────────────────────
        public sealed class Result
        {
            public string Path;    // 完整路径（调用前已确认 File.Exists）
            public string Source;  // 来源描述，写日志用
        }

        /// <summary>视作“视频”的扩展名（不含点号，小写）。</summary>
        private static readonly HashSet<string> VideoExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "mp4","m4v","mkv","avi","mov","wmv","asf","flv","f4v","swf",
            "ts","m2ts","mts","m2t","tp","trp","mpg","mpeg","mpe","m2v","mpv","mp4v",
            "rm","rmvb","webm","ogv","ogm","3gp","3g2","vob","divx","mxf","wtv","dv","dv4",
            "hlv","mk5","mp5"
        };

        private const int MaxRecentLinks = 60;   // 只查最近修改的这么多个 .lnk，避免全目录扫
        private const int RecentFreshHours = 24; // .lnk 超过这个岁数就当过期，不再当作“最后打开”

        /// <summary>
        /// 已知播放器进程名（小写，不含 .exe）。
        /// 迅雷影音 = <c>Xmp.exe</c>（外壳）+ <c>APlayer.exe</c>（播放内核，真正握着文件句柄的那个）。
        /// </summary>
        private static readonly string[] PlayerProcessNames =
        {
            "xmp", "aplayer", "xlplayer", "thunderplayer", "vlplayer",
            "vlc", "potplayermini", "potplayermini64",
            "mpc-hc", "mpc-hc64", "mpc-be", "mpc-be64",
            "mpv", "mpvnet", "kmplayer", "kmp64", "gomplayer", "gom64",
            "splash", "bsplayer", "smplayer", "qqplayer", "mplayer",
            "wmplayer", "quicktime", "winamp"
        };

        // ── 对外入口 ─────────────────────────────────────────────────────────

        /// <summary>按来源优先级返回第一个命中的视频文件；全都没有则返回 null。</summary>
        public static Result Find()
        {
            return FromPlayingPlayer() ?? FromRecentFolder();
        }

        /// <summary>路径的扩展名是否算视频。</summary>
        public static bool IsVideoPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            string ext;
            try { ext = Path.GetExtension(path); } catch { return false; }
            if (string.IsNullOrEmpty(ext)) return false;
            return VideoExts.Contains(ext.TrimStart('.'));
        }

        // ══════════════════════════════════════════════════════════════════════
        //  来源 ①：播放器进程当前打开着的视频（句柄枚举 → 路径还原）
        // ══════════════════════════════════════════════════════════════════════

        private sealed class Cand
        {
            public string Path;
            public string Name;   // 进程名，写日志用
            public int Pid;
            public int Count;     // 同一路径被开过几次句柄（正在播的通常 > 1）
            public long Size;
        }

        private static Result FromPlayingPlayer()
        {
            // 1) 收集播放器进程
            var players = new List<Process>();
            var names = new Dictionary<int, string>();
            var pids = new HashSet<int>();
            foreach (var p in Process.GetProcesses())
            {
                try
                {
                    string n = p.ProcessName;
                    if (!IsPlayerProcess(n)) { p.Dispose(); continue; }
                    players.Add(p);
                    names[p.Id] = n;
                    pids.Add(p.Id);
                }
                catch { try { p.Dispose(); } catch { } }
            }
            if (players.Count == 0) return null;

            int fgPid = 0;
            try
            {
                IntPtr fg = GetForegroundWindow();
                if (fg != IntPtr.Zero) GetWindowThreadProcessId(fg, out fgPid);
            }
            catch { fgPid = 0; }

            var byPath = new Dictionary<string, Cand>(StringComparer.OrdinalIgnoreCase);
            try
            {
                var handleMap = SnapshotHandles(pids);
                if (handleMap != null)
                {
                    foreach (var kv in handleMap)
                    {
                        IntPtr hp = OpenProcess(ProcessDupHandle, false, kv.Key);
                        if (hp == IntPtr.Zero) continue;
                        try
                        {
                            string name;
                            if (!names.TryGetValue(kv.Key, out name) || string.IsNullOrEmpty(name)) name = "播放器";
                            foreach (IntPtr hv in kv.Value)
                            {
                                string raw = ResolveFileHandle(hp, hv);
                                if (raw == null) continue;
                                string path = NormalizeDevicePath(raw);
                                if (!IsVideoPath(path)) continue;
                                string full;
                                try { full = Path.GetFullPath(path); } catch { full = path; }

                                Cand c;
                                if (byPath.TryGetValue(full, out c)) c.Count++;
                                else byPath[full] = new Cand { Path = full, Name = name, Pid = kv.Key, Count = 1 };
                            }
                        }
                        finally { CloseHandle(hp); }
                    }
                }
            }
            catch { /* 任何枚举失败都当作“没找到”，交给下一个来源 */ }
            finally { foreach (var p in players) { try { p.Dispose(); } catch { } } }

            if (byPath.Count == 0) return null;

            var list = new List<Cand>();
            foreach (var c in byPath.Values)
            {
                bool ok;
                try { ok = File.Exists(c.Path); } catch { ok = false; }
                if (!ok) continue;
                try { c.Size = new FileInfo(c.Path).Length; } catch { c.Size = 0; }
                list.Add(c);
            }
            if (list.Count == 0) return null;

            list.Sort((a, b) =>
            {
                // 前台进程优先（用户刚在看的那个播放器）
                int af = (fgPid != 0 && a.Pid == fgPid) ? 1 : 0;
                int bf = (fgPid != 0 && b.Pid == fgPid) ? 1 : 0;
                int r = bf.CompareTo(af);
                if (r != 0) return r;
                r = b.Count.CompareTo(a.Count);      // 被开过更多次句柄的更可能是正在播的
                if (r != 0) return r;
                r = b.Size.CompareTo(a.Size);        // 再兜底：片子大的优先
                if (r != 0) return r;
                return string.CompareOrdinal(a.Path, b.Path);
            });

            var best = list[0];
            return new Result { Path = best.Path, Source = best.Name + " 正在打开" };
        }

        private static bool IsPlayerProcess(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            name = name.Trim().ToLowerInvariant();
            for (int i = 0; i < PlayerProcessNames.Length; i++)
                if (name == PlayerProcessNames[i]) return true;
            return false;
        }

        // ── 句柄快照（只挑目标进程的）─────────────────────────────────────────

        private const int SystemExtendedHandleInformation = 64;
        private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004); // 0xC0000004
        private const uint ProcessDupHandle = 0x0040;
        private const uint DuplicateSameAccess = 0x00000002;

        [StructLayout(LayoutKind.Sequential)]
        private struct HandleEntry
        {
            public IntPtr Object;
            public IntPtr UniqueProcessId;
            public IntPtr HandleValue;
            public uint GrantedAccess;
            public ushort CreatorBackTraceIndex;
            public ushort ObjectTypeIndex;
            public uint HandleAttributes;
            public uint Reserved;
        }

        [DllImport("ntdll.dll")]
        private static extern int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int ret);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DuplicateHandle(IntPtr srcProc, IntPtr src, IntPtr dstProc,
                                                   out IntPtr dst, uint access, bool inherit, uint options);

        [DllImport("kernel32.dll")]
        private static extern IntPtr GetCurrentProcess();

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr h);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(IntPtr h, StringBuilder buf, int len, uint flags);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);

        /// <summary>系统全量句柄表里，只摘出 <paramref name="pids"/> 这些进程的句柄值。</summary>
        private static Dictionary<int, List<IntPtr>> SnapshotHandles(HashSet<int> pids)
        {
            if (pids == null || pids.Count == 0) return null;

            int size = 16 << 20;                       // 16MB 起步（约 40 万句柄），不够再翻倍
            for (int attempt = 0; attempt < 6; attempt++)
            {
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    int ret;
                    int st = NtQuerySystemInformation(SystemExtendedHandleInformation, buf, size, out ret);
                    if (st == StatusInfoLengthMismatch)
                    {
                        size = Math.Max(ret, size * 2) + (1 << 20);
                        continue;
                    }
                    if (st < 0) return null;           // 其它错误：放弃

                    long count = Marshal.ReadIntPtr(buf).ToInt64();
                    if (count <= 0 || count > 20000000L) return null;

                    int entrySize = Marshal.SizeOf(typeof(HandleEntry));
                    IntPtr first = IntPtr.Add(buf, IntPtr.Size * 2);
                    var map = new Dictionary<int, List<IntPtr>>();

                    for (long i = 0; i < count; i++)
                    {
                        IntPtr p = IntPtr.Add(first, (int)(i * entrySize));
                        int pid = Marshal.ReadIntPtr(p, IntPtr.Size).ToInt32();
                        if (!pids.Contains(pid)) continue;

                        List<IntPtr> list;
                        if (!map.TryGetValue(pid, out list)) { list = new List<IntPtr>(64); map[pid] = list; }
                        list.Add(Marshal.ReadIntPtr(p, IntPtr.Size * 2));
                    }
                    return map;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            return null;
        }

        /// <summary>把（已对准源进程的）句柄复制到本进程并问出它的文件路径；不是文件就返回 null。</summary>
        private static string ResolveFileHandle(IntPtr procHandle, IntPtr src)
        {
            IntPtr dup;
            if (!DuplicateHandle(procHandle, src, GetCurrentProcess(),
                                 out dup, 0, false, DuplicateSameAccess)) return null;
            try
            {
                var sb = new StringBuilder(1024);
                uint n = GetFinalPathNameByHandleW(dup, sb, sb.Capacity, 0);
                if (n == 0 || n >= (uint)sb.Capacity) return null;
                return sb.ToString();
            }
            catch { return null; }
            finally { CloseHandle(dup); }
        }

        /// <summary>去掉 <c>GetFinalPathNameByHandle</c> 给的 <c>\\?\</c> / <c>\\?\UNC\</c> 前缀。</summary>
        private static string NormalizeDevicePath(string p)
        {
            if (string.IsNullOrEmpty(p)) return null;
            if (p.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) return @"\\" + p.Substring(8);
            if (p.StartsWith(@"\\?\", StringComparison.Ordinal)) return p.Substring(4);
            return p;
        }

        // ══════════════════════════════════════════════════════════════════════
        //  来源 ②：Recent 目录的 .lnk（只在 24 小时内改过的才采纳）
        // ══════════════════════════════════════════════════════════════════════

        private static Result FromRecentFolder()
        {
            string dir;
            try { dir = Environment.GetFolderPath(Environment.SpecialFolder.Recent); }
            catch { return null; }
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;

            var infos = new List<FileInfo>();
            try
            {
                foreach (var f in Directory.EnumerateFiles(dir, "*.lnk"))
                {
                    try { infos.Add(new FileInfo(f)); } catch { }
                }
            }
            catch { return null; }

            infos.Sort((a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
            if (infos.Count > MaxRecentLinks) infos.RemoveRange(MaxRecentLinks, infos.Count - MaxRecentLinks);

            DateTime cutoff = DateTime.UtcNow.AddHours(-RecentFreshHours);
            foreach (var fi in infos)
            {
                if (fi.LastWriteTimeUtc < cutoff) break;   // 已按时间倒序，后面的更旧

                string target;
                try
                {
                    if (!TryReadLnkTarget(File.ReadAllBytes(fi.FullName), out target)) continue;
                }
                catch { continue; }
                if (!IsVideoPath(target)) continue;
                try { if (!File.Exists(target)) continue; } catch { continue; }

                return new Result
                {
                    Path = target,
                    Source = "最近使用记录（" + fi.Name + "）"
                };
            }
            return null;
        }

        // ── .lnk 目标解析（纯函数，可单测）────────────────────────────────────
        /// <summary>
        /// 从 Shell Link（.lnk）字节里读出目标路径 —— 只走 LinkInfo 的 LocalBasePath，
        /// 优先 Unicode 版本，退而求其次用 ANSI（且只在结果纯 ASCII 时才采纳，避免乱码路径）。
        /// </summary>
        internal static bool TryReadLnkTarget(byte[] b, out string target)
        {
            target = null;
            if (b == null || b.Length < 76) return false;
            // HeaderSize == 0x0000004C 且 CLSID = {00021401-0000-0000-C000-000000000046}
            if (BitConverter.ToUInt32(b, 0) != 0x0000004Cu) return false;

            uint flags = BitConverter.ToUInt32(b, 20);
            int off = 76;
            if ((flags & 0x01u) != 0)                        // HasLinkTargetIDList
            {
                if (off + 2 > b.Length) return false;
                off += 2 + BitConverter.ToUInt16(b, off);
            }
            if ((flags & 0x02u) == 0) return false;          // HasLinkInfo
            if (off + 28 > b.Length) return false;

            int li = off;
            uint liSize = BitConverter.ToUInt32(b, li);
            uint liHdr = BitConverter.ToUInt32(b, li + 4);
            uint liFlags = BitConverter.ToUInt32(b, li + 8);
            if ((liFlags & 0x01u) == 0) return false;        // VolumeIDAndLocalBasePath
            if (liHdr < 0x1C || liHdr > 0x1000) return false;
            if (liSize < liHdr || li + liSize > b.Length) return false;

            string basePath = null, suffix = null;
            if (liHdr >= 0x24)
            {
                basePath = ReadZ(b, li, liSize, BitConverter.ToUInt32(b, li + 28), true);
                suffix = ReadZ(b, li, liSize, BitConverter.ToUInt32(b, li + 32), true);
            }
            if (string.IsNullOrEmpty(basePath))
            {
                basePath = ReadZ(b, li, liSize, BitConverter.ToUInt32(b, li + 16), false);
                suffix = ReadZ(b, li, liSize, BitConverter.ToUInt32(b, li + 24), false);
            }
            if (string.IsNullOrEmpty(basePath)) return false;

            target = basePath + (suffix ?? "");
            return target.Length > 0;
        }

        private static string ReadZ(byte[] b, int li, uint liSize, uint rel, bool unicode)
        {
            if (rel == 0 || rel >= liSize) return null;
            int p = li + (int)rel;
            if (p < 0 || p >= b.Length) return null;
            if (unicode)
            {
                var sb = new StringBuilder();
                for (int i = p; i + 1 < b.Length; i += 2)
                {
                    char c = (char)(b[i] | (b[i + 1] << 8));
                    if (c == '\0') break;
                    sb.Append(c);
                }
                string s = sb.ToString();
                // 目标路径里不该有控制字符
                foreach (char c in s) if (c < 0x20) return null;
                return s.Length > 0 ? s : null;
            }
            var sb2 = new StringBuilder();
            for (int i = p; i < b.Length; i++)
            {
                if (b[i] == 0) break;
                sb2.Append((char)b[i]);
            }
            string t = sb2.ToString();
            foreach (char c in t) if (c > 0x7E) return null;  // 非纯 ASCII 就放弃，避免 ANSI 乱码
            return t.Length > 0 ? t : null;
        }
    }
}
