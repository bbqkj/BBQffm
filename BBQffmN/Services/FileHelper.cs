using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Ffm.Services
{
    /// <summary>通用文件 / 字符串工具（对应旧工程 Form1.utils 的静态部分与原 Form1.redundancy 中的路径处理）</summary>
    public static class FileHelper
    {
        /// <summary>格式化文件大小</summary>
        public static string FormatSize(long filesize)
        {
            if (filesize < 0) return "0";
            if (filesize >= 1024L * 1024 * 1024) return string.Format("{0:0.00} GB", filesize / (1024.0 * 1024 * 1024));
            if (filesize >= 1024L * 1024) return string.Format("{0:0.00} MB", filesize / (1024.0 * 1024));
            if (filesize >= 1024L) return string.Format("{0:0.00} KB", filesize / 1024.0);
            return string.Format("{0:0.00} bytes", (double)filesize);
        }

        /// <summary>取两个符号之间的内容</summary>
        public static string GetValueBetween(string input, string startSymbol, string endSymbol)
        {
            if (string.IsNullOrEmpty(input)) return "";
            string pattern = string.Format("{0}(.*?){1}", Regex.Escape(startSymbol), Regex.Escape(endSymbol));
            Match match = Regex.Match(input, pattern);
            return match.Groups.Count > 1 ? match.Groups[1].Value : "";
        }

        /// <summary>替换最后一次出现的子串</summary>
        public static string ReplaceLast(string input, string oldValue, string newValue)
        {
            int index = input.LastIndexOf(oldValue, StringComparison.Ordinal);
            if (index < 0) return input;

            var sb = new StringBuilder(input.Length - oldValue.Length + newValue.Length);
            sb.Append(input.Substring(0, index));
            sb.Append(newValue);
            sb.Append(input.Substring(index + oldValue.Length, input.Length - index - oldValue.Length));
            return sb.ToString();
        }

        /// <summary>
        /// 生成输出路径（在文件名末尾追加后缀）。
        /// suffixToMp4 / suffixToJpg 对应旧工程的 checkBox5 / checkBox7。
        /// </summary>
        public static string CoverPath(string oldPath, string addPath, bool isModifySuffix,
                                       bool suffixToMp4, bool suffixToJpg)
        {
            if (string.IsNullOrEmpty(oldPath)) return oldPath;

            string[] paths = oldPath.Split('.');
            if (paths.Length < 2) return oldPath + addPath;

            string name = paths[paths.Length - 2];
            string path2 = ReplaceLast(oldPath, name + ".", name + addPath + ".");

            if (isModifySuffix && (suffixToMp4 || suffixToJpg))
            {
                string suffix = paths[paths.Length - 1];
                if (IsAppointFile(suffix, FfmConfig.VIDEO_EXTENSIONS))
                    path2 = ReplaceLast(path2, "." + suffix, ".mp4");
                else if (IsAppointFile(suffix, FfmConfig.IMAGE_EXTENSIONS))
                    path2 = ReplaceLast(path2, "." + suffix, ".jpg");
            }
            return path2;
        }

        /// <summary>扩展名是否在允许表内（不区分大小写）</summary>
        public static bool IsAppointFile(string suffix, string extensionList)
        {
            if (suffix == null) return false;
            return extensionList.Contains(suffix.ToLowerInvariant());
        }

        /// <summary>按文件名判断扩展名是否在允许表内</summary>
        public static bool IsAppointFileByFileName(string fileName, string extensionList)
        {
            if (string.IsNullOrEmpty(fileName)) return false;
            string[] paths = fileName.Split('.');
            string extension = paths[paths.Length - 1].Replace("\"", "").Replace("'", "");
            return extensionList.Contains(extension.ToLowerInvariant());
        }

        /// <summary>
        /// 这个路径是不是本地 m3u8 播放列表（不区分大小写）。
        /// <para>
        /// 「允许加载扩展名（本地 m3u8 专用）」跟着它自动开关（R83）：m3u8 里的分片是
        /// .ts/.key 这类扩展名，不给 <c>-allowed_extensions ALL</c> ffmpeg 直接拒读；
        /// 处理普通文件时留着它，等于无谓地放开任意扩展名。
        /// </para>
        /// </summary>
        public static bool IsM3u8Path(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            return string.Equals(Path.GetExtension(path), ".m3u8", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>删除文件（直接删除，不进回收站）</summary>
        public static void DeleteFile(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path)) File.Delete(path);
            }
            catch { /* 忽略：临时文件删除失败不影响主流程 */ }
        }

        /// <summary>把文件送进回收站</summary>
        public static void DeleteToRecycleBin(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
                Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(
                    path,
                    Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs,
                    Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            }
            catch { /* 忽略 */ }
        }

        /// <summary>把 "HH:MM:SS.ms" / "MM:SS.ms" 解析为秒</summary>
        public static double ParseTimeToSeconds(string timeString)
        {
            if (string.IsNullOrWhiteSpace(timeString)) return 0;

            string[] parts = timeString.Split(':');
            try
            {
                if (parts.Length == 3)
                    return int.Parse(parts[0]) * 3600 + int.Parse(parts[1]) * 60
                           + double.Parse(parts[2], CultureInfo.InvariantCulture);
                if (parts.Length == 2)
                    return int.Parse(parts[0]) * 60 + double.Parse(parts[1], CultureInfo.InvariantCulture);
                return double.Parse(timeString, CultureInfo.InvariantCulture);
            }
            catch { return 0; }
        }

        /// <summary>毫秒 → HH:mm:ss.fff</summary>
        public static string MsToTimeText(double ms)
        {
            if (ms < 0) ms = 0;
            return new DateTime(1900, 1, 1, 0, 0, 0).AddMilliseconds(ms).ToString("HH:mm:ss.fff");
        }

        // ════════════════ 时间文本框滚轮调值 ════════════════
        //
        // 「起点时间 / 终点时间」两个框支持把滚轮用在该段数字上：
        // 每格 ±1 个单位 —— 毫秒 1ms、秒 1s、分 1min、时 1h，
        // 所以越界会自然进位（00:00:59.500 的秒段上滚 → 00:01:00.500），
        // 显示出来的每一段恒为正常时间值；整体再夹到 [0, 上限]。

        /// <summary>时间文本能表示的最大值：MsToTimeText 按 DateTime 格式化，时到 23 就进位了</summary>
        public static readonly double MaxTimeTextMs = 23 * 3600000d + 59 * 60000d + 59 * 1000d + 999d;

        /// <summary>从右往左各段的单位权重（毫秒）；最后一段由 '.' 引出时按毫秒算</summary>
        private static readonly int[] TimeWeightsWithMs = { 1, 1000, 60000, 3600000 };
        private static readonly int[] TimeWeightsNoMs = { 1000, 60000, 3600000 };

        /// <summary>
        /// 滚轮调值：把 <paramref name="text"/> 里第 <paramref name="caret"/> 个字符所在的
        /// 那一段数字 ±1 个单位后重新格式化返回。
        /// 返回 null 表示「没落在任何数字段上 / 文本解析不了」——调用方据此放行滚轮给页面滚动。
        /// </summary>
        public static string StepTimeText(string text, int caret, int direction, double maxMs)
        {
            int weight = TimeFieldWeightAt(text, caret);
            if (weight <= 0) return null;

            double ms;
            if (!TryParseTimeText(text, out ms)) return null;

            double next = ms + direction * weight;
            if (next < 0) next = 0;

            double limit = maxMs > 0 ? Math.Min(maxMs, MaxTimeTextMs) : MaxTimeTextMs;
            if (next > limit) next = limit;

            return MsToTimeText(next);
        }

        /// <summary>
        /// 字符下标 <paramref name="caret"/> 落在时间文本的哪一段上？返回该段的单位权重（毫秒），
        /// 0 = 不在任何数字上。段按「连续数字」切分，权重从右往左数：
        /// 最右段前面是 '.' 就是毫秒，否则是秒；再往左依次 ×60（分 / 时）。
        /// </summary>
        public static int TimeFieldWeightAt(string text, int caret)
        {
            if (string.IsNullOrEmpty(text)) return 0;

            if (caret >= text.Length) caret = text.Length - 1;
            while (caret > 0 && !char.IsDigit(text[caret])) caret--;   // 点在分隔符上 → 取左边最近的数字
            if (caret < 0 || !char.IsDigit(text[caret])) return 0;

            var starts = new List<int>();
            var ends = new List<int>();
            int s = -1;
            for (int i = 0; i <= text.Length; i++)
            {
                bool digit = i < text.Length && char.IsDigit(text[i]);
                if (digit) { if (s < 0) s = i; }
                else if (s >= 0) { starts.Add(s); ends.Add(i); s = -1; }
            }
            if (starts.Count == 0 || starts.Count > 4) return 0;

            bool msLast = starts[starts.Count - 1] > 0 && text[starts[starts.Count - 1] - 1] == '.';
            int[] weights = msLast ? TimeWeightsWithMs : TimeWeightsNoMs;

            for (int k = 0; k < starts.Count; k++)
            {
                if (caret < starts[k] || caret >= ends[k]) continue;
                int fromRight = starts.Count - 1 - k;
                return fromRight < weights.Length ? weights[fromRight] : 0;
            }
            return 0;
        }

        /// <summary>毫秒 → 时分秒（无毫秒）</summary>
        public static string MsToClock(double ms)
        {
            if (ms < 0) ms = 0;
            var t = TimeSpan.FromMilliseconds(ms);
            return t.Hours > 0
                ? string.Format("{0}:{1:00}:{2:00}", (int)t.TotalHours, t.Minutes, t.Seconds)
                : string.Format("{0:00}:{1:00}", t.Minutes, t.Seconds);
        }

        /// <summary>尝试把 HH:mm:ss.fff 解析为毫秒</summary>
        public static bool TryParseTimeText(string text, out double ms)
        {
            ms = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;
            TimeSpan ts;
            if (TimeSpan.TryParse(text.Trim(), out ts))
            {
                ms = ts.TotalMilliseconds;
                return true;
            }
            return false;
        }
    }
}
