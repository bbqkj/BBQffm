using System;
using System.Collections.Generic;

namespace Ffm.Services
{
    /// <summary>
    /// 一种「输出视频编码」（R89）。
    /// <para>
    /// 旧版只有一个 bool <c>UseNvenc</c>：命令拼装处到处写
    /// <c>UseNvenc ? "-c:v h264_nvenc " : "-c:v libx264 "</c>，加一种编码就要改五处。
    /// 现在统一收成这张表 —— **加格式 = 表里加一行**，命令拼装只认 <see cref="EncoderArgs"/> /
    /// <see cref="QualityArgs"/>。
    /// </para>
    /// </summary>
    public sealed class VideoEncoderProfile
    {
        // 🔴 必须写成**属性**，不能写字段：WPF 的 DisplayMemberPath / SelectedValuePath 走反射
        //    只认属性 —— 写成字段的话下拉会显示类名、SelectedValue 也永远拿不到值
        //    （R89 第一版就踩了这个：下拉里 5 行全是 "Ffm.Services.VideoEncoderProfile"，
        //     选中后 core 一点没变，最后仍然输出 H.264）。

        /// <summary>存注册表的 id（稳定值，改名会让老配置失效）</summary>
        public string Id { get; set; }

        /// <summary>下拉框显示名。极简模式窗口只有 651 宽，必须短</summary>
        public string Label { get; set; }

        /// <summary>传给 <c>-c:v</c> 的编码器名</summary>
        public string FfmpegName { get; set; }

        /// <summary>编码族：h264 / hevc / av1。判「能不能流复制 / 能不能智能剪辑」用它</summary>
        public string Codec { get; set; }

        /// <summary>是不是 GPU 硬件编码</summary>
        public bool Hardware { get; set; }

        /// <summary>HEVC 进 mp4 / mov 必须打 <c>-tag:v hvc1</c>，否则 Apple 系不认（默认是 hev1）</summary>
        public bool Hvc1InMp4 { get; set; }

        /// <summary>下拉框悬浮提示</summary>
        public string Tip { get; set; }

        /// <summary>
        /// 「无」：命令里**一个视频参数都不给**（既没有 <c>-c:v</c> 也没有 <c>-crf</c> / <c>-cq</c>），
        /// 完全由 ffmpeg 按**输出容器**决定用哪个编码器（mp4 / mov → libx264，默认 CRF 23；avi → mpeg4）。
        /// <para>
        /// 🔴 这**不是**「保持源编码」。ffmpeg 在不给 <c>-c:v</c> 时不会沿用输入的编码器，
        /// 只会按容器挑默认值 —— 想真的不动编码、秒转换容器，得走「快速剪辑 · 帧同步」
        /// 或本地 m3u8 模式那两条 <c>-c copy</c>（R100 用户实测踩过这个误解）。
        /// </para>
        /// </summary>
        public bool Auto { get; set; }

        /// <summary>
        /// 「固定码率系数」留空 / 填 <c>-1</c> 时用的质量档（R91），取各自的「视觉接近无损」值。
        /// <para>
        /// 🔴 **必须给，不能让 ffmpeg 用自己的默认**：三家默认档差得太远 ——
        /// x264 默认 CRF 23、x265 默认 CRF 28、NVENC 不给 <c>-cq</c> 就走默认 VBR。
        /// 用户以为「都留 -1 ＝ 同画质」，实际拿到三个完全不同的档位。实测同一片 4K 素材：
        /// H.264 21.2 Mbps（VMAF 92.9）、H.265 4.5 Mbps（91.1）、H.265 NVENC 只剩 2.3 Mbps（83.2）。
        /// </para>
        /// <para>
        /// 数值按「各自刻度上的透明档」给，不能照搬一个数：
        /// x265 的 CRF 刻度比 x264 高 3~4（x265 官方默认 28 ≈ x264 23），
        /// 所以 H.264 取 20、H.265 取 22；硬编 CQ 与 CRF 基本同刻度；
        /// SVT-AV1 的 CRF 刻度更"紧"（默认 35），取 26。
        /// </para>
        /// </summary>
        public int DefaultQuality { get; set; }

        /// <summary>质量参数的显示名，如 <c>CRF 20</c> / <c>CQ 20</c>（提示文案用）</summary>
        public string DefaultQualityLabel
        {
            get { return (Hardware ? "CQ " : "CRF ") + DefaultQuality; }
        }

        /// <summary>UIA / 无障碍读到的名字（ComboBox 的项名取 ToString）</summary>
        public override string ToString() { return Label; }

        /// <summary><c>-c:v xxx </c>；「无」返回空串（一个参数都不给）</summary>
        public string EncoderArgs() { return Auto ? "" : "-c:v " + FfmpegName + " "; }

        /// <summary>
        /// 质量参数。<b>软编用 <c>-crf</c>、硬编用 <c>-cq</c></b> —— 与旧版
        /// <c>UseNvenc ? "-cq " : "-crf "</c> 完全一致，不许在这里偷偷加 <c>-rc</c> / <c>-b:v</c>，
        /// 那会改变老用户已经在用的画质档位。
        /// <para>「无」同样不给：用户选它要的就是「什么都不传」，只留 <c>-crf</c> 不算。</para>
        /// </summary>
        public string QualityArgs(string crf) { return Auto ? "" : (Hardware ? "-cq " : "-crf ") + crf + " "; }
    }

    /// <summary>
    /// 输出编码候选表（R89 五种编码 + R100 的「无」）。容器一律 mp4。
    /// <para>
    /// 顺序按编码族分组，方便用户在一个下拉里找。**id 一旦发布就不能改**（要写注册表）。
    /// </para>
    /// </summary>
    public static class EncoderCatalog
    {
        /// <summary>
        /// 默认编码 = 「无」（R100）：一个视频参数都不给，交给 ffmpeg 按容器决定。
        /// 与旧版「普通剪辑不带 -c:v」的行为一致，所以它是最安全的默认值。
        /// 🔴 「清空配置缓存」也回落到这里（ConfigView.OnClearCache）。
        /// </summary>
        public const string DefaultId = "auto";

        public static readonly VideoEncoderProfile[] All =
        {
            // R100：用户要求「无」当默认、且排第一 —— 它是**唯一不改变行为**的选项
            // （旧版普通剪辑本来就不带 -c:v），其余五种都会强制指定编码器。
            new VideoEncoderProfile
            {
                Id = "auto", Label = "无（不传参数）", FfmpegName = "",
                Codec = "", Hardware = false, Hvc1InMp4 = false, DefaultQuality = 23, Auto = true,
                Tip = "命令里不出现 -c:v、也不出现 -crf，完全交给 ffmpeg 按输出容器决定"
                    + "（mp4 / mov → libx264，默认 CRF 23）。&#10;"
                    + "⚠ 这仍然是重新编码，不会保留源编码；"
                    + "&#10;⚠ 想做「不动编码、秒转换容器」请用「快速剪辑 · 帧同步」或本地 m3u8 模式（-c copy）。"
                    + "&#10;⚠ 选它时「画质 / 码率系数」不生效（什么都不传）。"
            },
            new VideoEncoderProfile
            {
                Id = "h264_x264", Label = "H.264 · x264", FfmpegName = "libx264",
                Codec = "h264", Hardware = false, Hvc1InMp4 = false, DefaultQuality = 20,
                Tip = "H.264 / AVC 软件编码（x264）。兼容性最好，同画质下体积比 H.265 大。"
            },
            new VideoEncoderProfile
            {
                Id = "h264_nvenc", Label = "H.264 · NVENC", FfmpegName = "h264_nvenc",
                Codec = "h264", Hardware = true, Hvc1InMp4 = false, DefaultQuality = 20,
                Tip = "H.264 / AVC 硬件编码（NVIDIA GPU）。速度极快，同码率画质略逊于 x264；需要 NVIDIA 显卡。"
            },
            new VideoEncoderProfile
            {
                Id = "hevc_x265", Label = "H.265 · x265", FfmpegName = "libx265",
                Codec = "hevc", Hardware = false, Hvc1InMp4 = true, DefaultQuality = 22,
                Tip = "H.265 / HEVC 软件编码（x265）。同画质比 H.264 小得多，但编码慢、老设备可能播不动。&#10;输出自动打 hvc1 标记，Apple 系才认。"
            },
            new VideoEncoderProfile
            {
                Id = "hevc_nvenc", Label = "H.265 · NVENC", FfmpegName = "hevc_nvenc",
                Codec = "hevc", Hardware = true, Hvc1InMp4 = true, DefaultQuality = 22,
                Tip = "H.265 / HEVC 硬件编码（NVIDIA GPU）。需要 Maxwell 二代以后的显卡。&#10;输出自动打 hvc1 标记，Apple 系才认。"
            },
            new VideoEncoderProfile
            {
                Id = "av1_svt", Label = "AV1 · SVT", FfmpegName = "libsvtav1",
                Codec = "av1", Hardware = false, Hvc1InMp4 = false, DefaultQuality = 26,
                Tip = "AV1 软件编码（SVT-AV1）。同画质体积最小，但编码慢、2023 年以前的设备多半播不动。"
            }
        };

        /// <summary>按 id 找；找不到（老配置 / 手改注册表）时回落到默认，绝不返回 null。</summary>
        public static VideoEncoderProfile Find(string id)
        {
            if (!string.IsNullOrEmpty(id))
            {
                foreach (var p in All)
                    if (string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) return p;
            }
            return All[0];
        }

        /// <summary>
        /// 老注册表迁移：<c>CHECKBOX11</c>（旧版「h264_nvenc」勾选框）→ 新 id。
        /// 没存过就返回 <c>null</c>（交调用方走默认），存过 <c>false</c> 也当默认。
        /// </summary>
        public static string MigrateFromNvencCheckbox(bool? oldValue)
        {
            if (oldValue == true) return "h264_nvenc";
            return null;
        }
    }
}
