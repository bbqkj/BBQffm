using System;

namespace Ffm.Services
{
    /// <summary>
    /// 输出画质档位（R92）。
    /// <para>
    /// 为什么需要这张表：CRF / CQ 是**各编码器私有的刻度**，不是标准 ——
    /// 用户在「固定码率系数」里填一个数字，换编码后画质就变了。
    /// 所以这里把「画质」抽象成档位，每个档位对每种编码族各给一个值。
    /// <para>
    /// 🔴 R97：三列**全部实测重标**（之前那套 23/28/35 是照抄各厂家默认值，等于把
    /// 「编码默认」又写了一遍）。标定方法：拿用户自己的 4K 竖屏素材取 4 秒，
    /// 以 x264 的 CRF 18 / 23 / 27 / 31 为基准（VMAF 99.28 / 97.69 / 95.01 / 90.58），
    /// 在同一素材上扫 x265 18~33、SVT-AV1 20~44，找 VMAF 最近的档位。
    /// </para>
    /// <para>
    /// 实测结论：**x265 的刻度几乎跟 x264 一样**（差 0~1，不是业界传说的 +5），
    /// AV1 的偏移随画质下降而放大（高画质 +3、低画质 +13）。
    /// 传说里的「x265 28 ≈ x264 23」在 VMAF 上不成立：28 比 23 低 3.2 分，只是体积只有 1/5。
    /// </para>
    /// </para>
    /// <para>
    /// 🔴 <c>-1</c> 是保留值 = <b>不拼 <c>-crf</c> / <c>-cq</c>，交回 ffmpeg 自己决定</b>
    /// （R92 用户明确要求，覆盖 R91 那版「-1 映射到接近无损档」的行为）。
    /// 后果：x264 走 23、x265 走 28、AV1 走 35，而 NVENC 没有 CRF，不传 <c>-cq</c>
    /// 就走默认 VBR —— 实测同一片 4K 素材只剩 2.3 Mbps / VMAF 88.67。
    /// 这是厂家设定，照实透传，不做特殊处理。
    /// </para>
    /// </summary>
    public sealed class QualityProfile
    {
        // 🔴 必须全是**属性**：下拉框 DisplayMemberPath / SelectedValuePath 走反射，只认属性
        //    （R89 的 VideoEncoderProfile 踩过：写成字段，下拉 5 行全是类名）

        /// <summary>存注册表的 id（稳定值，改名会让老配置失效）</summary>
        public string Id { get; set; }

        /// <summary>下拉框显示名</summary>
        public string Label { get; set; }

        /// <summary>H.264 族的取值</summary>
        public int H264 { get; set; }

        /// <summary>H.265 / HEVC 族的取值（实测刻度与 x264 差 0~1）</summary>
        public int H265 { get; set; }

        /// <summary>AV1 族的取值（实测高画质段比 x264 高 3、低画质段高 13；SVT 默认 35）</summary>
        public int Av1 { get; set; }

        /// <summary>悬浮提示</summary>
        public string Tip { get; set; }

        /// <summary>「自定义」不是真档位：用户手改数字后落到这里，没有固定取值</summary>
        public bool IsCustom { get; set; }

        /// <summary>本档位在指定编码族上的 CRF / CQ 值；自定义返回 <c>-1</c>（由界面上的数字说了算）</summary>
        public int ValueFor(string codec)
        {
            if (IsCustom) return -1;
            if (string.Equals(codec, "hevc", StringComparison.OrdinalIgnoreCase)) return H265;
            if (string.Equals(codec, "av1", StringComparison.OrdinalIgnoreCase)) return Av1;
            return H264;
        }

        /// <summary>显示用，如 <c>CRF 23</c>（自定义返回空串）</summary>
        public string ValueLabel(string codec)
        {
            if (IsCustom) return "";
            int v = ValueFor(codec);
            return v < 0 ? "编码默认" : "CRF " + v.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        public override string ToString() { return Label; }
    }

    /// <summary>
    /// 画质档位表（R92）。加档位 = 表里加一行。
    /// </summary>
    public static class QualityCatalog
    {
        /// <summary>出厂档位：不传参，与旧版（R91 之前）完全一致</summary>
        public const string DefaultId = "default";

        /// <summary>用户手改数字后的状态，不参与持久化语义</summary>
        public const string CustomId = "custom";

        public static readonly QualityProfile[] Levels =
        {
            new QualityProfile
            {
                Id = DefaultId, Label = "编码默认", H264 = -1, H265 = -1, Av1 = -1,
                Tip = "不指定画质参数，交给编码器自己决定（x264 = 23、x265 = 28、AV1 = 35）。&#10;⚠ 这是厂家默认，不是「同等画质」：x265 那边的 28 比下面「高画质」的 24 低一档、体积只剩约 1/3。&#10;⚠ 硬件编码（NVENC）没有 CRF 默认值，不传 CQ 时走默认码率控制，画质会明显偏低。"
            },
            new QualityProfile
            {
                Id = "ultra", Label = "极高画质", H264 = 18, H265 = 18, Av1 = 20,
                Tip = "接近视觉无损（实测 VMAF 99.2~99.3），三种编码换着用观感一致。体积最大。"
            },
            new QualityProfile
            {
                Id = "high", Label = "高画质", H264 = 23, H265 = 24, Av1 = 31,
                Tip = "跟 H.264 CRF 23 同画质（实测 VMAF 97.6~97.7）。体积约为 H.264 的 40%（H.265）、35%（AV1）。"
            },
            new QualityProfile
            {
                Id = "medium", Label = "中画质", H264 = 27, H265 = 27, Av1 = 37,
                Tip = "实测 VMAF 95.0~95.4：小屏 / 手机上看不出，大屏细看能察觉。"
            },
            new QualityProfile
            {
                Id = "low", Label = "低画质", H264 = 31, H265 = 31, Av1 = 44,
                Tip = "实测 VMAF 90.4~90.8：优先省空间，压缩感明显。适合粗看 / 归档预览。"
            }
        };

        /// <summary>「自定义」占位项，只在手改数字后出现（不进 <see cref="Levels"/>）</summary>
        public static readonly QualityProfile Custom = new QualityProfile
        {
            Id = CustomId, Label = "自定义", IsCustom = true,
            Tip = "手动改动过「固定码率系数」，不属于任何预设档位。&#10;重新选一个档位会覆盖你填的数字。"
        };

        /// <summary>按 id 找；认 <c>custom</c>；其他找不到的一律回落默认档，绝不返回 null</summary>
        public static QualityProfile Find(string id)
        {
            if (!string.IsNullOrEmpty(id))
            {
                if (string.Equals(id, CustomId, StringComparison.OrdinalIgnoreCase)) return Custom;
                foreach (var p in Levels)
                    if (string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase)) return p;
            }
            return Levels[0];
        }

        /// <summary>
        /// 反查：给定 CRF 值与编码族，落在哪个档位上。找不到就返回 <see cref="Custom"/>。
        /// <para>
        /// <c>-1</c> / 空 一律当「编码默认」。注意同一个数字在不同编码族上落点不同
        /// （R97 后 23 在 h264 是「高画质」、在 hevc 找不到对应档 → 自定义），所以必须带 codec。
        /// <para>行为变化：以前 hevc 的 28 正好落在「高画质」，现在表里的高画质是 24，
        /// 手填 28 会被判成「自定义」。这是对的 —— 28 是厂家默认，不是同画质档。</para>
        /// </para>
        /// </summary>
        public static QualityProfile Match(int crf, string codec)
        {
            if (crf < 0) return Levels[0];
            foreach (var p in Levels)
                if (p.ValueFor(codec) == crf) return p;
            return Custom;
        }

        /// <summary>
        /// <c>-1</c>（编码默认）在指定编码器上**实际等于多少** —— 用于把真值显示到
        /// 「码率系数」标签里（用户要求：`码率系数(23)`）。
        /// <para>
        /// 软编就是各家原生默认（x264 23 / x265 28 / AV1 35，见 <see cref="VendorDefaultCrf"/>）。
        /// 硬编（NVENC）没有 CRF / CQ，不传参时由驱动走默认码率控制，没有对应数值 → 返回「自动」。
        /// </para>
        /// </summary>
        public static string DefaultValueText(VideoEncoderProfile enc)
        {
            if (enc == null) return "";
            if (enc.Auto) return "";            // 「无」不传任何质量参数 → 没有「实际生效值」可报
            if (enc.Hardware) return "自动";
            int v = VendorDefaultCrf(enc.Codec);
            return v > 0 ? v.ToString(System.Globalization.CultureInfo.InvariantCulture) : "";
        }

        /// <summary>
        /// 各编码器的**厂家默认 CRF**（不传 <c>-crf</c> 时真正用的值）。
        /// <para>
        /// 🔴 不能从 <see cref="Levels"/> 里捞：R97 把档位表改成「同画质重标」后，
        /// 「高画质」= 23/24/31，已经不等于厂家默认的 23/28/35 了。
        /// 这三个数是拿裸码流 sha1 对齐验证过的（不传参 与 显式给该值 输出完全一致），
        /// 不是抄文档。AV1 由 SVT-AV1 自己打 `BRC mode / rate factor : CRF / 35`。
        /// </para>
        /// </summary>
        public static int VendorDefaultCrf(string codec)
        {
            if (string.Equals(codec, "hevc", StringComparison.OrdinalIgnoreCase)) return 28;
            if (string.Equals(codec, "av1", StringComparison.OrdinalIgnoreCase)) return 35;
            return 23;      // h264 / x264
        }
    }
}
