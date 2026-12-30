using System;
using System.Collections.Generic;
using System.IO;

namespace Ffm.Services
{
    /// <summary>
    /// MP4 / MOV 关键帧索引直读（「帧读取方案 · 方案三」）。
    /// <para>
    /// 原理：关键帧在 MP4 容器里就是「同步样本」，<c>moov &gt; trak &gt; mdia &gt; minf &gt; stbl</c> 下的
    /// <c>stss</c>（Sync Sample Box）直接列出了它们的样本号；再用 <c>stts</c>（样本号→解码时间）、
    /// <c>ctts</c>（解码时间→显示时间偏移）、<c>mdhd</c>（时间基 timescale）换算成秒。
    /// 这几个盒都在 moov 里，**只 seek 读几百字节**，与文件大小无关 —— 4.6 GB 的片子也是毫秒级。
    /// </para>
    /// <para>
    /// 只读不写、只 seek 不整读。任何异常（不是 MP4 / 没有 stss / 结构损坏 / 分片 MP4 / 全 I 帧无索引）
    /// 一律返回 <c>false</c>，由调用方回退 —— 绝不抛异常、绝不给半截结果。
    /// </para>
    /// </summary>
    public static class Mp4KeyframeIndex
    {
        /// <summary>容器盒（里面还要继续往下看）；其余盒当作叶子。</summary>
        private static readonly HashSet<string> Containers = new HashSet<string>(StringComparer.Ordinal)
        {
            "moov", "trak", "mdia", "minf", "stbl", "edts", "dinf", "udta", "mvex", "moof", "traf"
        };

        /// <summary>递归最大层数（防御畸形文件套娃）</summary>
        private const int MaxDepth = 10;

        /// <summary>单层最多认的盒数（防御畸形文件）</summary>
        private const int MaxBoxes = 200000;

        /// <summary>样本总数上限（约 23 小时 60fps 才到 500 万）；超了当结构异常，回退</summary>
        private const long MaxSamples = 5000000L;

        /// <summary>一个盒的位置信息（Type 为 4 字符盒名；Payload / End 是文件内绝对偏移）</summary>
        private struct Box
        {
            public string Type;
            public long Payload;
            public long End;
        }

        /// <summary>stts / ctts 的一条「游程」：Count 个样本共用同一个 Delta / 偏移</summary>
        private struct Run
        {
            public long Count;
            public long Value;
        }

        /// <summary>
        /// 尝试直读 MP4 索引，拿到全部关键帧时间（秒，升序；语义同 ffprobe 的 pts_time，可能带负值）。
        /// 成功返回 <c>true</c> 且 <paramref name="seconds"/> 非空；任何不可用情况返回 <c>false</c>。
        /// </summary>
        public static bool TryReadKeyframeTimes(string file, out List<double> seconds)
        {
            seconds = null;
            if (string.IsNullOrEmpty(file)) return false;

            try
            {
                FileStream fs;
                try
                {
                    // 共享读：视频可能正被预览 / ffmpeg 占用；RandomAccess 提示这是 seek 场景
                    fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite,
                                        8192, FileOptions.RandomAccess);
                }
                catch
                {
                    return false;
                }

                using (fs)
                {
                    long len;
                    try { len = fs.Length; }
                    catch { return false; }
                    if (len < 16) return false;

                    // ① 顶层找 moov（可能在前也可能在尾，都不影响 —— 只 seek 不整读）
                    Box moov = default(Box);
                    bool hasMoov = false;
                    foreach (Box b in ReadBoxes(fs, 0, len))
                    {
                        if (b.Type == "moov") { moov = b; hasMoov = true; break; }
                    }
                    if (!hasMoov) return false;

                    // ② moov 的直接子级 trak，逐个看能不能凑齐 mdhd + stts + stss
                    Box chosen = default(Box);
                    bool chosenAny = false;

                    foreach (Box child in ReadBoxes(fs, moov.Payload, moov.End))
                    {
                        if (child.Type != "trak") continue;
                        if (FindBox(fs, child, "mdhd", 0).Type == null) continue;
                        if (FindBox(fs, child, "stts", 0).Type == null) continue;
                        if (FindBox(fs, child, "stss", 0).Type == null) continue;

                        // 优先视频轨：音频 / 字幕轨一般没有 stss，畸形文件里才可能出现
                        if (string.Equals(ReadHandlerType(fs, child), "vide", StringComparison.Ordinal))
                        {
                            chosen = child;
                            chosenAny = true;
                            break;
                        }
                        if (!chosenAny) { chosen = child; chosenAny = true; }
                    }
                    if (!chosenAny) return false;

                    // ③ 取三个索引盒的载荷，按样本号换算成秒
                    Box mdhdB = FindBox(fs, chosen, "mdhd", 0);
                    Box sttsB = FindBox(fs, chosen, "stts", 0);
                    Box stssB = FindBox(fs, chosen, "stss", 0);
                    Box cttsB = FindBox(fs, chosen, "ctts", 0);

                    long timescale = ReadTimescale(ReadPayload(fs, mdhdB));
                    if (timescale <= 0) return false;

                    // ③.5 edit list：ffmpeg 报告 frame pts_time 时会把 elst 的 media_time 减掉
                    //      （去掉 B 帧重排序带来的起始延迟）。不减的话整片会偏一个固定量 ——
                    //      实拍 1080p60 片子偏 512/15360 = 33.3ms，足以让吸附点落到相邻关键帧上。
                    long movieTimescale = ReadTimescale(ReadPayload(fs, FindBox(fs, moov, "mvhd", 0)));
                    if (movieTimescale <= 0) movieTimescale = 1000;
                    long mediaShift, emptyDelay;
                    ReadEditList(ReadPayload(fs, FindBox(fs, chosen, "elst", 0)), out mediaShift, out emptyDelay);
                    double editOffsetSec = (double)emptyDelay / movieTimescale;

                    List<Run> stts = ReadStts(ReadPayload(fs, sttsB));
                    if (stts == null || stts.Count == 0) return false;

                    List<Run> ctts = cttsB.Type != null ? ReadCtts(ReadPayload(fs, cttsB)) : null;
                    if (ctts != null && ctts.Count == 0) ctts = null;

                    uint[] sync = ReadStss(ReadPayload(fs, stssB));
                    if (sync == null || sync.Length == 0) return false;

                    long totalSamples = 0;
                    foreach (Run r in stts)
                    {
                        totalSamples += r.Count;
                        if (totalSamples > MaxSamples) return false;
                    }
                    if (totalSamples <= 0) return false;

                    var list = new List<double>(sync.Length);
                    long runStartSample = 0;      // 当前 stts 游程的起始样本号（0 基）
                    long runStartTime = 0;        // 该样本号处的 DTS（时间基单位）
                    int ri = 0;
                    long cStartSample = 0;        // 当前 ctts 游程的起始样本号
                    int ci = 0;

                    foreach (uint sn in sync)     // stss 本身升序
                    {
                        long idx = (long)sn - 1;  // 转 0 基
                        if (idx < 0 || idx >= totalSamples) continue;

                        while (ri < stts.Count && idx >= runStartSample + stts[ri].Count)
                        {
                            runStartSample += stts[ri].Count;
                            runStartTime += stts[ri].Count * stts[ri].Value;
                            ri++;
                        }
                        if (ri >= stts.Count) break;

                        long dts = runStartTime + (idx - runStartSample) * stts[ri].Value;

                        long offset = 0;
                        if (ctts != null)
                        {
                            while (ci < ctts.Count && idx >= cStartSample + ctts[ci].Count)
                            {
                                cStartSample += ctts[ci].Count;
                                ci++;
                            }
                            if (ci < ctts.Count) offset = ctts[ci].Value;
                        }

                        // ffprobe 的 pts_time 打印到 6 位小数，这里对齐到同一位，保证两种方案逐值可比
                        list.Add(Math.Round(editOffsetSec + (dts + offset - mediaShift) / (double)timescale, 6));
                    }

                    if (list.Count == 0) return false;
                    list.Sort();
                    seconds = list;
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        // ───────────────────────────── 盒遍历 ─────────────────────────────

        /// <summary>读 [start,end) 内的**本层**盒（不递归内容）；畸形 / 截断时安全停下。</summary>
        private static List<Box> ReadBoxes(FileStream fs, long start, long end)
        {
            var list = new List<Box>();
            byte[] buf = new byte[16];
            long pos = start;

            while (pos + 8 <= end)
            {
                fs.Position = pos;
                if (ReadFull(fs, buf, 8) < 8) break;

                long size = ((long)buf[0] << 24) | ((long)buf[1] << 16) | ((long)buf[2] << 8) | buf[3];
                string type = Ascii(buf, 4);
                long header = 8;

                if (size == 1)                       // 64 位长度：再多 8 字节扩展长度
                {
                    if (ReadFull(fs, buf, 8) < 8) break;
                    size = 0;
                    for (int i = 0; i < 8; i++) size = (size << 8) | buf[i];
                    header = 16;
                }
                else if (size == 0)                  // 「到文件 / 父盒末尾」
                {
                    size = end - pos;
                }

                if (size < header) break;

                long boxEnd = pos + size;
                if (boxEnd > end) boxEnd = end;      // 截断文件：夹到父边界

                list.Add(new Box { Type = type, Payload = pos + header, End = boxEnd });
                if (list.Count > MaxBoxes) break;

                pos = boxEnd;
            }
            return list;
        }

        /// <summary>在某盒里递归（只下穿容器盒）找第一个指定类型的盒；找不到返回 Type == null 的默认值。</summary>
        private static Box FindBox(FileStream fs, Box parent, string type, int depth)
        {
            if (depth > MaxDepth) return default(Box);

            foreach (Box b in ReadBoxes(fs, parent.Payload, parent.End))
            {
                if (b.Type == type) return b;
                if (Containers.Contains(b.Type))
                {
                    Box hit = FindBox(fs, b, type, depth + 1);
                    if (hit.Type != null) return hit;
                }
            }
            return default(Box);
        }

        /// <summary>读 trak 的 hdlr 里 handler_type（"vide"/"soun"...）；读不到返回 null。</summary>
        private static string ReadHandlerType(FileStream fs, Box trak)
        {
            Box hdlr = FindBox(fs, trak, "hdlr", 0);
            if (hdlr.Type == null) return null;

            byte[] data = ReadPayload(fs, hdlr);
            if (data == null || data.Length < 12) return null;
            return Ascii(data, 8);   // ver/flags(4) + pre_defined(4) + handler_type(4)
        }

        private static byte[] ReadPayload(FileStream fs, Box b)
        {
            long size = b.End - b.Payload;
            if (size <= 0 || size > 64L * 1024 * 1024) return null;   // 索引盒不可能这么大，防跑偏
            var data = new byte[size];
            fs.Position = b.Payload;
            return ReadFull(fs, data, (int)size) == (int)size ? data : null;
        }

        // ───────────────────────────── 具体盒解析 ─────────────────────────────

        /// <summary>mdhd → 时间基（v0 在偏移 12、v1 在偏移 20）</summary>
        private static long ReadTimescale(byte[] d)
        {
            if (d == null || d.Length < 4) return 0;
            if (d[0] == 1) return d.Length >= 24 ? U32(d, 20) : 0;
            return d.Length >= 16 ? U32(d, 12) : 0;
        }

        /// <summary>
        /// elst（edit list）→ 起点的两段修正量（单位：media_time 用媒体时间基、emptyDelay 用电影时间基）。
        /// <para>
        /// 条目里 media_time &lt; 0 表示「空 edit」（延迟），累加它的 segment_duration；
        /// 第一条 media_time ≥ 0 的条目给出真正的起始裁剪量，取到即停 ——
        /// 这与 ffmpeg mov demuxer 把 pts 归位到 0 的做法一致。
        /// </para>
        /// </summary>
        private static void ReadEditList(byte[] d, out long mediaShift, out long emptyDelay)
        {
            mediaShift = 0;
            emptyDelay = 0;
            if (d == null || d.Length < 8) return;

            bool v1 = d[0] == 1;
            uint count = (uint)U32(d, 4);
            int entrySize = v1 ? 20 : 12;
            int o = 8;

            for (uint i = 0; i < count; i++, o += entrySize)
            {
                if (o + entrySize > d.Length) break;

                long segDur, mediaTime;
                if (v1)
                {
                    segDur = U64(d, o);
                    mediaTime = I64(d, o + 8);
                }
                else
                {
                    segDur = U32(d, o);
                    mediaTime = I32(d, o + 4);
                }

                if (mediaTime < 0) emptyDelay += segDur;   // 空 edit：先把延迟攒起来
                else { mediaShift = mediaTime; return; }   // 第一条实 edit：起始裁剪量
            }
        }

        /// <summary>stts → 游程表（Count 个样本共用 Value 个时间基单位）</summary>
        private static List<Run> ReadStts(byte[] d)
        {
            if (d == null || d.Length < 8) return null;
            uint count = (uint)U32(d, 4);
            if (count > (uint)((d.Length - 8) / 8)) return null;   // 声明条数超过实际长度：畸形

            var list = new List<Run>((int)count);
            int o = 8;
            for (uint i = 0; i < count; i++, o += 8)
                list.Add(new Run { Count = U32(d, o), Value = U32(d, o + 4) });
            return list;
        }

        /// <summary>ctts → 游程表（v1 的偏移是有符号的）</summary>
        private static List<Run> ReadCtts(byte[] d)
        {
            if (d == null || d.Length < 8) return null;
            uint count = (uint)U32(d, 4);
            if (count > (uint)((d.Length - 8) / 8)) return null;

            bool signed = d[0] == 1;
            var list = new List<Run>((int)count);
            int o = 8;
            for (uint i = 0; i < count; i++, o += 8)
            {
                long off = signed ? (long)I32(d, o + 4) : U32(d, o + 4);
                list.Add(new Run { Count = U32(d, o), Value = off });
            }
            return list;
        }

        /// <summary>stss → 同步样本号（1 基）数组</summary>
        private static uint[] ReadStss(byte[] d)
        {
            if (d == null || d.Length < 8) return null;
            uint count = (uint)U32(d, 4);
            if (count > (uint)((d.Length - 8) / 4)) return null;

            var arr = new uint[count];
            int o = 8;
            for (uint i = 0; i < count; i++, o += 4) arr[i] = (uint)U32(d, o);
            return arr;
        }

        // ───────────────────────────── 小工具 ─────────────────────────────

        private static int ReadFull(Stream s, byte[] buf, int count)
        {
            int total = 0;
            while (total < count)
            {
                int n = s.Read(buf, total, count - total);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        private static long U32(byte[] b, int o)
        {
            return ((long)b[o] << 24) | ((long)b[o + 1] << 16) | ((long)b[o + 2] << 8) | b[o + 3];
        }

        private static int I32(byte[] b, int o)
        {
            return (b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3];
        }

        private static long U64(byte[] b, int o)
        {
            long v = 0;
            for (int i = 0; i < 8; i++) v = (v << 8) | b[o + i];
            return v;
        }

        private static long I64(byte[] b, int o)
        {
            return U64(b, o);
        }

        private static string Ascii(byte[] b, int o)
        {
            var chars = new char[4];
            for (int i = 0; i < 4; i++)
            {
                char c = (char)b[o + i];
                chars[i] = (c >= 32 && c < 127) ? c : '.';
            }
            return new string(chars);
        }
    }
}
