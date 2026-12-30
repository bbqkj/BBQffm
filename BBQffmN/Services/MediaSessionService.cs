using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Windows.Media.Control;

namespace Ffm.Services
{
    /// <summary>
    /// 读「播放器此刻播放到哪了」—— 给「选择时间范围」标题上的同步图标用，一键把播放器的进度
    /// 捞到起点游标上。
    ///
    /// 数据来源：<b>系统媒体控件（SMTC）</b>，也就是按音量键时左上角弹出的那个播放条背后的接口。
    /// 播放器只要接了它（PotPlayer / VLC 3.0.12+ / mpv / WMP / 浏览器…），就能读到
    /// 「位置 / 总长 / 曲名 / 播放状态」，精度到毫秒，且与播放器是否无痕完全无关。
    ///
    /// ⛔ 为什么不用别的路子（都实测过，全不通）：
    ///   · PotPlayer 命令行：只有 <c>/seek</c>（设置位置），**没有读取位置**的选项。
    ///   · PotPlayer 界面：DirectX 自绘，UIA 树是空的，读不到时间文字。
    ///   · 迅雷影音：Electron/CEF，UIA 树只有空 Pane；且**根本没接入 SMTC**。
    ///
    /// ✅ SMTC 实测（PotPlayer 播 0719-1.mp4）：Position = 00:01:16.726、EndTime = 00:56:11.818、
    ///    Title = "0719-1.mp4" —— 播放器暂停时该值会停住不动，正好是「找到点 → 暂停 → 点同步」的用法。
    ///
    /// 纯读取：只查询会话状态，不播放 / 不暂停 / 不跳转、不写任何东西。
    /// 全程 try/catch，任何失败都返回空列表，绝不抛出、绝不弹窗。
    /// </summary>
    internal static class MediaSessionService
    {
        /// <summary>一个播放器会话的当前状态。</summary>
        public sealed class Info
        {
            public string AppId;        // SourceAppUserModelId，如 "PotPlayerMini64.exe"
            public string AppName;      // 友好名，如 "PotPlayer"
            public string Title;        // 媒体标题，播放本地文件时通常就是文件名
            public long PositionMs;     // 当前位置（相对 StartTime）
            public long DurationMs;     // 总长（EndTime - StartTime）
            public bool IsPlaying;
        }

        /// <summary>标题与当前载入文件同名时的加分（高于「正在播放」）。</summary>
        private const int ScoreTitleMatch = 1000;
        private const int ScorePlaying = 100;
        /// <summary>已知的本地播放器加分：标题对不上时，别让浏览器会话把播放器挤掉。</summary>
        private const int ScoreKnownPlayer = 50;
        private const int ScoreBrowser = -50;

        /// <summary>浏览器（网页里播的多是流，句柄/位置都不是本地文件）。</summary>
        private static readonly string[] BrowserApps =
        {
            "chrome", "msedge", "firefox", "brave", "opera", "vivaldi", "iexplore", "360se", "qqbrowser", "sogouexplorer"
        };

        /// <summary>常见播放器的友好名（键 = AUMID 前缀，小写）。</summary>
        private static readonly KeyValuePair<string, string>[] KnownApps =
        {
            new KeyValuePair<string, string>("potplayer", "PotPlayer"),
            new KeyValuePair<string, string>("vlc",       "VLC"),
            new KeyValuePair<string, string>("mpv",       "mpv"),
            new KeyValuePair<string, string>("mpc-hc",    "MPC-HC"),
            new KeyValuePair<string, string>("mpc-be",    "MPC-BE"),
            new KeyValuePair<string, string>("wmplayer",  "Windows Media Player"),
            new KeyValuePair<string, string>("zune",      "电影和电视"),
            new KeyValuePair<string, string>("kmplayer",  "KMPlayer"),
            new KeyValuePair<string, string>("gom",       "GOM Player"),
            new KeyValuePair<string, string>("qqplayer",  "QQ 影音"),
        };

        // ── 对外入口 ─────────────────────────────────────────────────────────

        /// <summary>
        /// 枚举当前所有接了系统媒体控件的会话。<b>阻塞调用线程</b>（SMTC 是异步接口），
        /// 调用方应放到后台线程（如 <c>Task.Run</c>）。失败 / 超时返回空列表。
        /// </summary>
        public static List<Info> Query()
        {
            var list = new List<Info>();
            try
            {
                var op = GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
                if (op == null) return list;

                var task = op.AsTask();
                if (!task.Wait(3000)) return list;   // 3 秒拿不到就放弃，绝不让界面干等
                var mgr = task.Result;
                if (mgr == null) return list;

                foreach (var s in mgr.GetSessions())
                {
                    var info = ReadOne(s);
                    if (info != null) list.Add(info);
                }
            }
            catch { /* 任何异常都当作「没有可读的播放器」 */ }
            return list;
        }

        /// <summary>
        /// 从会话列表里挑最匹配的一个：优先「标题 = 当前载入的文件名」，其次「正在播放」，
        /// 再次列表顺序。挑不到返回 null。
        /// </summary>
        public static Info Pick(List<Info> all, string currentVideoPath)
        {
            if (all == null || all.Count == 0) return null;

            string fileName = null;
            try
            {
                if (!string.IsNullOrEmpty(currentVideoPath) &&
                    currentVideoPath.IndexOf("://", StringComparison.Ordinal) < 0)
                    fileName = Path.GetFileName(currentVideoPath);
            }
            catch { }

            Info best = null;
            int bestScore = int.MinValue;
            for (int i = 0; i < all.Count; i++)
            {
                var it = all[i];
                if (it == null) continue;

                int score = 0;
                if (!string.IsNullOrEmpty(fileName) && !string.IsNullOrEmpty(it.Title))
                {
                    // 播放器给的标题可能带后缀装饰，用「包含」判等更稳（忽略大小写）
                    if (it.Title.IndexOf(fileName, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        fileName.IndexOf(it.Title, StringComparison.OrdinalIgnoreCase) >= 0)
                        score += ScoreTitleMatch;
                }
                if (it.IsPlaying) score += ScorePlaying;
                score += IsKnownPlayer(it.AppId) ? ScoreKnownPlayer : 0;
                score += IsBrowser(it.AppId) ? ScoreBrowser : 0;
                score -= i;   // 同分时靠前的优先

                if (score > bestScore) { bestScore = score; best = it; }
            }
            return best;
        }

        /// <summary>是否是「能播本地文件」的常见播放器。</summary>
        private static bool IsKnownPlayer(string appId)
        {
            if (string.IsNullOrEmpty(appId)) return false;
            string lower = appId.ToLowerInvariant();
            foreach (var kv in KnownApps)
            {
                if (lower.IndexOf(kv.Key, StringComparison.Ordinal) >= 0) return true;
            }
            foreach (var p in new[] { "potplayer", "vlc", "mpv", "mpc-", "kmplayer", "gom", "splash", "bsplayer", "smplayer" })
            {
                if (lower.IndexOf(p, StringComparison.Ordinal) >= 0) return true;
            }
            return false;
        }

        /// <summary>是否是浏览器会话。网页里播的通常是流，位置与本地文件对不上。</summary>
        private static bool IsBrowser(string appId)
        {
            if (string.IsNullOrEmpty(appId)) return false;
            string lower = appId.ToLowerInvariant();
            foreach (var b in BrowserApps)
            {
                if (lower.IndexOf(b, StringComparison.Ordinal) >= 0) return true;
            }
            return false;
        }

        /// <summary>友好名：把 AUMID 变成「PotPlayer」这种可读文字。</summary>
        public static string FriendlyName(string appId)
        {
            if (string.IsNullOrEmpty(appId)) return "播放器";
            string lower = appId.ToLowerInvariant();
            foreach (var kv in KnownApps)
            {
                if (lower.IndexOf(kv.Key, StringComparison.Ordinal) >= 0) return kv.Value;
            }
            try
            {
                string name = Path.GetFileNameWithoutExtension(appId);   // 去掉 .exe / 包名后缀
                int bang = name.IndexOf('!');                            // UWP AUMID 形如 App_pfn!AppId
                if (bang >= 0) name = name.Substring(bang + 1);
                return string.IsNullOrEmpty(name) ? appId : name;
            }
            catch { return appId; }
        }

        // ── 内部 ─────────────────────────────────────────────────────────────

        private static Info ReadOne(GlobalSystemMediaTransportControlsSession s)
        {
            if (s == null) return null;
            var info = new Info();
            try { info.AppId = s.SourceAppUserModelId; } catch { }
            info.AppName = FriendlyName(info.AppId);

            try
            {
                var pb = s.GetPlaybackInfo();
                if (pb != null) info.IsPlaying = pb.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            }
            catch { }

            try
            {
                var propsOp = s.TryGetMediaPropertiesAsync();
                if (propsOp != null)
                {
                    var t = propsOp.AsTask();
                    if (t.Wait(1500) && t.Result != null) info.Title = t.Result.Title;
                }
            }
            catch { }

            try
            {
                var tl = s.GetTimelineProperties();
                if (tl != null)
                {
                    // Position 是相对 StartTime 的，减去它才与 ffmpeg 的时间轴对齐
                    info.PositionMs = (long)(tl.Position - tl.StartTime).TotalMilliseconds;
                    info.DurationMs = (long)(tl.EndTime - tl.StartTime).TotalMilliseconds;
                    if (info.PositionMs < 0) info.PositionMs = 0;
                }
            }
            catch { }

            // 完全没有位置信息（有些会话只报标题）就没意义，丢弃
            if (info.DurationMs <= 0) return null;
            return info;
        }
    }
}
