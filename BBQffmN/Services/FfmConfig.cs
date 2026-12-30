using System;

namespace Ffm.Services
{
    /// <summary>全局可配置项（路径、扩展名表、网络代理），对应旧工程 Configuration 类</summary>
    public static class FfmConfig
    {
        /// <summary>日志文件名（默认）</summary>
        public const string LOG_PATH_DEFAULT = "ffm-log.txt";

        /// <summary>当前日志路径</summary>
        public static string LOG_PATH = LOG_PATH_DEFAULT;

        /// <summary>截图缓存文件前缀（默认）</summary>
        public const string PIC_PATH_DEFAULT = "screenffm";

        /// <summary>当前截图缓存文件前缀</summary>
        public static string PIC_PATH = PIC_PATH_DEFAULT;

        // ════════════════ 预览缓存目录（R60）════════════════

        /// <summary>预览缓存目录默认名（放在日志所在目录下的 <c>cache</c> 文件夹）。</summary>
        public const string CACHE_DIR_DEFAULT = "cache";

        /// <summary>当前预览缓存目录（空 = 用默认）。</summary>
        public static string CACHE_DIR = "";

        /// <summary>日志文件所在目录（绝对路径）。</summary>
        public static string LogDirectory
        {
            get
            {
                try
                {
                    string full = System.IO.Path.GetFullPath(LOG_PATH);
                    string dir = System.IO.Path.GetDirectoryName(full);
                    if (!string.IsNullOrEmpty(dir)) return dir;
                }
                catch { }
                return AppDomain.CurrentDomain.BaseDirectory;
            }
        }

        /// <summary>默认缓存目录的绝对路径（日志同级的 cache 文件夹）。</summary>
        public static string CacheDirDefaultFull
        {
            get { return System.IO.Path.Combine(LogDirectory, CACHE_DIR_DEFAULT); }
        }

        /// <summary>当前生效的缓存目录绝对路径（相对路径按日志目录解析）。</summary>
        public static string CacheDirFull
        {
            get
            {
                string v = CACHE_DIR;
                if (string.IsNullOrEmpty(v) || v.Trim().Length == 0) return CacheDirDefaultFull;

                string p = v.Trim();
                try
                {
                    if (System.IO.Path.IsPathRooted(p)) return System.IO.Path.GetFullPath(p);
                    return System.IO.Path.GetFullPath(System.IO.Path.Combine(LogDirectory, p));
                }
                catch { return CacheDirDefaultFull; }
            }
        }

        /// <summary>自定义扩展名白名单</summary>
        public const string CUSTOM_EXTENSIONS = "webp、";

        /// <summary>图片扩展名表</summary>
        public const string IMAGE_EXTENSIONS = "bmp、jpg、jpeg、png、webp、";

        /// <summary>视频扩展名表</summary>
        public const string VIDEO_EXTENSIONS = "mp4、3gp、avi、flv、mov、rmvb、wmv、mpg、mpeg、rm、ram、swf、gif、ts、m3u8";

        // ════════════════ 网络代理（新项目新增能力） ════════════════

        /// <summary>网络代理地址默认值（本机 Clash Verge 的混合端口）</summary>
        public const string PROXY_URL_DEFAULT = "http://127.0.0.1:7897";

        /// <summary>是否启用网络代理（注册表 <c>CHECKBOX13</c>）</summary>
        public static bool PROXY_ENABLED = false;

        /// <summary>当前网络代理地址（注册表 <c>TEXTBOX12</c>）</summary>
        public static string PROXY_URL = PROXY_URL_DEFAULT;

        /// <summary>代理绕过名单：本地地址不走代理，避免本地 m3u8 被送去代理绕一圈</summary>
        public const string PROXY_BYPASS = "localhost,127.0.0.1,::1";

        // ════════════════ 关键帧读取方案（新项目新增能力） ════════════════
        //
        // 时间轴吸附要先拿到「全片关键帧」。三条路结果相同、代价差别巨大：
        //   旧方案   帧层逐帧遍历（-skip_frame nokey）——与旧工程逐参数一致，但 1080p60 长片要十几秒
        //   方案一   只读 packet 层的 flags（不解帧）——约快 3~4 倍，通用（任何容器都行）
        //   方案三   直读 MP4 的 stss 索引——毫秒级、与文件大小无关，但仅 mp4/mov
        // 复合方案 按 方案三 → 方案一 → 旧方案 逐级回退，保证「能快就快、不行就退到一定能用的那条」。
        // 各档失败时都会往下退，所以任何一种选择都不会让功能失效。

        /// <summary>旧方案：帧层 + -skip_frame nokey（与旧工程逐参数一致）</summary>
        public const int FrameReadLegacy = 0;

        /// <summary>方案一：packet 层 flags 筛 K（不解帧，仅解复用）</summary>
        public const int FrameReadPacket = 1;

        /// <summary>方案三：MP4 stss 索引直读（仅 mp4/mov；最快）</summary>
        public const int FrameReadStss = 2;

        /// <summary>复合方案：方案三 → 方案一 → 旧方案，逐级回退</summary>
        public const int FrameReadComposite = 3;

        /// <summary>
        /// 当前关键帧读取方案（注册表 <c>FRAME_READ_MODE</c>）。
        /// 默认 <see cref="FrameReadLegacy"/> —— 未主动选择时行为与旧版完全一致。
        /// </summary>
        public static int FRAME_READ_MODE = FrameReadLegacy;

        /// <summary>
        /// 某个方案对应的「尝试顺序」（前一个不可用就试下一个）。
        /// 最后一档恒为旧方案，保证链条上总有一条一定能跑通的路径。
        /// </summary>
        public static int[] FrameReadChain(int mode)
        {
            switch (mode)
            {
                case FrameReadPacket: return new[] { FrameReadPacket, FrameReadLegacy };
                case FrameReadStss: return new[] { FrameReadStss, FrameReadLegacy };
                case FrameReadComposite: return new[] { FrameReadStss, FrameReadPacket, FrameReadLegacy };
                default: return new[] { FrameReadLegacy };
            }
        }

        /// <summary>方案的中文名（写日志 / 排查用）</summary>
        public static string FrameReadName(int scheme)
        {
            switch (scheme)
            {
                case FrameReadPacket: return "方案一(packet)";
                case FrameReadStss: return "方案三(stss)";
                case FrameReadComposite: return "复合方案";
                default: return "旧方案(frame)";
            }
        }

        /// <summary>
        /// 当前真正要注入给 ffmpeg 的代理地址；未启用或地址为空时返回 <c>null</c>。
        /// 允许只填 <c>127.0.0.1:7897</c>（自动补 <c>http://</c>），省得用户记协议头。
        /// </summary>
        public static string EffectiveProxy
        {
            get
            {
                if (!PROXY_ENABLED) return null;

                string url = PROXY_URL == null ? "" : PROXY_URL.Trim();
                if (url.Length == 0) return null;

                if (url.IndexOf("://", StringComparison.Ordinal) < 0) url = "http://" + url;
                return url;
            }
        }

        // ════════════════ 输出文件夹（R106 用户要求） ════════════════
        //
        // 「配置 → 输出 → 输出文件夹」：勾选启用后，优先级高于压缩剪辑页「目标文件」里
        // 的文件夹路径 —— 文件名不变，文件夹部分整体换成这里（配置目录\原文件名）。
        // 不勾选（默认）时逐字节保持旧行为，一个字都不改。

        /// <summary>是否启用「输出文件夹」（注册表 <c>CHECKBOX17</c>）</summary>
        public static bool OUTPUT_DIR_ENABLED = false;

        /// <summary>输出文件夹（注册表 <c>TEXTBOX14</c>），空 = 不生效</summary>
        public static string OUTPUT_DIR = "";

        /// <summary>配置是否真的在起作用（勾选了 + 路径非空）</summary>
        public static bool OutputDirActive
        {
            get
            {
                return OUTPUT_DIR_ENABLED
                    && OUTPUT_DIR != null
                    && OUTPUT_DIR.Trim().Trim('"').Length > 0;
            }
        }

        /// <summary>
        /// 把目标路径的文件夹部分换成配置的输出文件夹（文件名原样保留）。
        /// <para>
        /// 未启用 / 配置为空 / 传进来的是空串 → **原样返回**，调用方不必自己判条件。
        /// </para>
        /// <para>
        /// 🔴 这里**只做字符串运算、绝不碰磁盘**：配置页每敲一个字都会调它（目标框要实时跟着变），
        /// 顺手 <c>CreateDirectory</c> 就会在 "E:"、"E:\成" 这种中间态上满地建垃圾目录。
        /// 目录不存在时 ffmpeg 自己会报 "Error opening output file"，报错里带着完整路径，看得懂。
        /// </para>
        /// </summary>
        public static string ApplyOutputDir(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return path;
            if (!OutputDirActive) return path;

            string dir = OUTPUT_DIR.Trim().Trim('"');
            string name = System.IO.Path.GetFileName(path.Trim().Trim('"'));
            if (name.Length == 0) return path;

            try { return System.IO.Path.Combine(dir, name); }
            catch { return path; }
        }
    }
}
