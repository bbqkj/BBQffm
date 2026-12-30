using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Ffm.Services;

namespace Ffm.Views
{
    public partial class ConfigView : UserControl
    {
        private readonly AppCore _core = AppCore.Instance;
        private bool _loading = true;

        // 预览滑块：拖动期间只改标签，停手 250ms 才落盘（连续挪格不能每次都清缓存重铺）
        private DispatcherTimer _previewSliderTimer;
        private bool _previewSliderDirty;

        // 快捷键改键：每个动作一个键位按钮；_capturing 非空表示正等用户按新键
        private readonly Dictionary<HotkeyAction, Button> _hotkeyBtns = new Dictionary<HotkeyAction, Button>();
        private readonly Dictionary<HotkeyAction, TextBlock> _hotkeyHints = new Dictionary<HotkeyAction, TextBlock>();
        private HotkeyAction? _capturing;

        /// <summary>画质档位下拉的数据源（R92）；「自定义」按需临时挂上，见 SyncQualityUi</summary>
        private readonly System.Collections.ObjectModel.ObservableCollection<QualityProfile> _qualityItems =
            new System.Collections.ObjectModel.ObservableCollection<QualityProfile>();

        /// <summary>任一选项变化时通知外部（例如目标文件名后缀需要重算）</summary>
        public event Action OptionsChanged;

        public ConfigView()
        {
            InitializeComponent();
            SetupPreviewSliders();
            BuildHotkeyRows();
            // R89：输出编码下拉（表在 Services/EncoderCatalog.cs）。加格式 = 表里加一行，这里不用动。
            // 必须在 Load() 之前灌好候选项，否则 PullFromCore 里的 SelectedValue 找不到项。
            CmbEncoder.ItemsSource = EncoderCatalog.All;
            // R92：画质档位（表在 Services/QualityCatalog.cs）。「自定义」按需临时挂上。
            foreach (var q in QualityCatalog.Levels) _qualityItems.Add(q);
            CmbQuality.ItemsSource = _qualityItems;
            Load();
            RefreshHotkeyUi();
            _loading = false;
            PushToCore();
        }

        /// <summary>
        /// 极简模式（R47 二·1）：把本页整体缩一档，套用压缩剪辑页同一套紧凑档
        /// （卡片内边距 / 间距、标题字号、勾选框字号、输入框 25 高、按钮 24 高）。
        /// 普通模式不做任何覆盖，关掉极简时**完全还原** XAML 里的普通档值。
        /// </summary>
        public void ApplyCompactMode(bool on)
        {
            // 卡片：内边距与卡片间距同压缩页（8,4 而非 7,2 —— 本页标题在卡内，
            // 顶部要留一点，否则「常规 / 快速剪辑」会贴住上边框）
            foreach (var card in new[] { CardGeneral, CardPreview, CardFrameRead, CardFastCut, CardOutput, CardProxy, CardHotkey, CardPaths })
            {
                card.Padding = on ? new Thickness(8, 4, 8, 4) : new Thickness(14, 12, 14, 12);
                card.Margin = on ? new Thickness(0, 0, 0, 2) : new Thickness(0, 0, 0, 12);
            }

            // 卡片标题：13 → 11（与压缩页紧凑档的小标题同一档）
            foreach (var ttl in new[] { TtlGeneral, TtlPreview, TtlFrameRead, TtlFastCut, TtlOutput, TtlProxy, TtlHotkey, TtlPaths })
            {
                ttl.FontSize = on ? 11 : 13;
                ttl.Margin = on ? new Thickness(0, 0, 0, 5) : new Thickness(0, 0, 0, 10);
            }

            // 勾选框 / 单选框：12.5 → 11
            foreach (var cb in new[] { ChkFitWindow, ChkLogPersist, ChkRecycle, ChkRememberSnap, ChkFastCut,
                                       ChkHeavyPreview, ChkNormalDiskCache, ChkHeavyDiskCache, ChkFullMemCache,
                                       ChkSuffixMp4, ChkSuffixJpg, ChkUniformRes, ChkM3u8, ChkProxy,
                                       ChkOutputDir })
                cb.FontSize = on ? 11 : (double)FindResource("FontSizeNormal");
            foreach (var rb in new[] { RadFrameLegacy, RadFramePacket, RadFrameStss, RadFrameComposite,
                                       RadFrameSync, RadFullEncode, RadSmart })
                rb.FontSize = on ? 11 : (double)FindResource("FontSizeNormal");

            // 输出编码 / 画质下拉（R89 / R92）：跟勾选框同一档
            foreach (var cb in new[] { CmbEncoder, CmbQuality })
            {
                cb.FontSize = on ? 11 : (double)FindResource("FontSizeNormal");
                cb.Height = on ? 25 : double.NaN;
                cb.MinHeight = 0;
            }

            // 预览滑块：高度 / 读数标签字号跟着缩一档
            foreach (var sl in new[] { SldNormalWidth, SldNormalFps, SldNormalThreads, SldNormalMemSpan, SldNormalMemBudget,
                                       SldHeavyWidth, SldHeavyFps, SldHeavyThreads, SldHeavyMemSpan, SldHeavyMemBudget })
            {
                sl.Height = on ? 18 : double.NaN;
                sl.Margin = on ? new Thickness(0, 0, 6, 0) : new Thickness(0, 0, 8, 0);
            }
            foreach (var lb in new[] { LblNormalWidth, LblNormalFps, LblNormalThreads, LblNormalMemSpan, LblNormalMemBudget,
                                       LblHeavyWidth, LblHeavyFps, LblHeavyThreads, LblHeavyMemSpan, LblHeavyMemBudget })
                lb.FontSize = on ? 10 : 11;

            // 输入框：25 高 / 12 号 / 内边距 4,0（同压缩页）
            foreach (var tb in new[] { TxtProxy, TxtLogPath, TxtPicPath, TxtPreviewCache, TxtOutputDir })
            {
                tb.Height = on ? 25 : double.NaN;
                tb.MinHeight = on ? 0 : 30;
                tb.FontSize = on ? 12 : (double)FindResource("FontSizeNormal");
                tb.Padding = on ? new Thickness(4, 0, 4, 0) : new Thickness(8, 5, 8, 5);
            }

            // 按钮：24 高 / 11 号（同压缩页操作按钮行）
            var buttons = new List<Button> { BtnResetHotkeys, BtnClearCache, BtnClearPreviewCache, BtnPreviewDefaults };
            buttons.AddRange(_hotkeyBtns.Values);
            foreach (var b in buttons)
            {
                b.Height = on ? 24 : double.NaN;
                b.MinHeight = on ? 26 : 30;
                b.FontSize = on ? 11 : (double)FindResource("FontSizeNormal");
                b.Padding = on ? new Thickness(8, 0, 8, 0) : new Thickness(14, 7, 14, 7);
            }
        }

        // ════════════════ 快捷键 ════════════════

        /// <summary>
        /// 按 Hotkeys.All 生成「动作名 | 键位格 | 说明」三列五行。
        /// 行内容用代码生成（不是 XAML）是为了让名称 / 说明 / 默认值只有一处来源 —— Hotkeys 表。
        /// </summary>
        private void BuildHotkeyRows()
        {
            HotkeyPanel.Children.Clear();
            _hotkeyBtns.Clear();
            _hotkeyHints.Clear();

            var nameStyle = FindResource("Fld") as Style;
            var hintStyle = FindResource("T.Caption") as Style;

            foreach (HotkeyAction action in Hotkeys.All)
            {
                var row = new Grid { Margin = new Thickness(0, 0, 0, 7) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var name = new TextBlock
                {
                    Text = Hotkeys.Label(action),
                    Style = nameStyle,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(name, 0);
                row.Children.Add(name);

                var btn = new Button
                {
                    Width = 118,
                    Tag = action,
                    Cursor = Cursors.Hand,
                    FontFamily = (FontFamily)FindResource("MonoFont"),
                    ToolTip = "点一下，然后按下要绑定的键（Esc 取消）"
                };
                btn.Click += OnHotkeyCaptureClick;
                btn.LostKeyboardFocus += OnHotkeyCaptureLost;
                // 代码生成的控件没有 x:Name，补一个稳定的 AutomationId（可访问性 + 自动化验证都要）
                AutomationProperties.SetAutomationId(btn, "Hotkey_" + action);
                Grid.SetColumn(btn, 1);
                row.Children.Add(btn);

                var hint = new TextBlock
                {
                    Margin = new Thickness(12, 0, 0, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Style = hintStyle
                };
                Grid.SetColumn(hint, 2);
                row.Children.Add(hint);

                HotkeyPanel.Children.Add(row);
                _hotkeyBtns[action] = btn;
                _hotkeyHints[action] = hint;
            }
        }

        /// <summary>把当前键位刷到按钮上（不写注册表，纯展示）</summary>
        private void RefreshHotkeyUi()
        {
            foreach (HotkeyAction action in Hotkeys.All)
            {
                Button btn = _hotkeyBtns[action];
                bool capturing = _capturing.HasValue && _capturing.Value == action;
                bool custom = !Hotkeys.IsDefault(action);

                btn.Content = capturing ? "按下新键…" : Hotkeys.KeyText(Hotkeys.Get(action));
                btn.FontWeight = capturing ? FontWeights.Bold : FontWeights.Normal;
                btn.Foreground = capturing
                    ? (Brush)FindResource("B.Amber")
                    : (custom ? (Brush)FindResource("B.Accent") : (Brush)FindResource("B.Text"));

                string text = Hotkeys.Hint(action);
                if (custom)
                    text += "　·　已改（默认 " + Hotkeys.KeyText(Hotkeys.DefaultOf(action)) + "）";
                _hotkeyHints[action].Text = text;
            }
        }

        private void SetHotkeyHint(string text)
        {
            LblHotkeyHint.Text = text;
        }

        private void OnHotkeyCaptureClick(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn == null) return;
            var action = (HotkeyAction)btn.Tag;

            // 再点一次同一个键位格 = 放弃改键
            if (_capturing.HasValue && _capturing.Value == action)
            {
                _capturing = null;
                RefreshHotkeyUi();
                SetHotkeyHint("已取消改键。");
                return;
            }

            _capturing = action;
            RefreshHotkeyUi();
            SetHotkeyHint("正在给「" + Hotkeys.Label(action) + "」改键：直接按下新键，Esc 取消。");
            Keyboard.Focus(btn);   // 拿到键盘焦点才收得到按键
        }

        /// <summary>
        /// 改键捕获入口。由 MainWindow 的窗口级 PreviewKeyDown 调用 ——
        /// 捕获期间焦点可能落在键位格、也可能还留在窗口根上，挂在按钮自己的 PreviewKeyDown
        /// 只能覆盖前一种情况，所以统一由窗口先接一手（和方向键那套兜底同一个思路）。
        /// 返回值表示是否消费了这次按键；没在改键时一律返回 false，不影响页面里的正常输入。
        /// </summary>
        public bool TryCaptureHotkey(KeyEventArgs e)
        {
            if (!_capturing.HasValue) return false;

            HotkeyAction action = _capturing.Value;
            Key key = Hotkeys.Normalize(e);

            // 只按了修饰键：继续等真正的键
            if (Hotkeys.IsModifierKey(key)) return true;

            if (key == Key.Escape)
            {
                _capturing = null;
                RefreshHotkeyUi();
                SetHotkeyHint("已取消改键。");
                return true;
            }

            HotkeyAction? owner = Hotkeys.FindOwner(key, action);
            if (owner.HasValue)
            {
                _capturing = null;
                RefreshHotkeyUi();
                SetHotkeyHint("「" + Hotkeys.KeyText(key) + "」已被「" + Hotkeys.Label(owner.Value)
                              + "」占用，请先改那一个。");
                return true;
            }

            Hotkeys.Set(action, key);   // 写注册表并广播，时间轴的提示文案会一起刷新
            _capturing = null;
            RefreshHotkeyUi();
            SetHotkeyHint("已把「" + Hotkeys.Label(action) + "」改为 " + Hotkeys.KeyText(key) + "。");
            return true;
        }

        private void OnHotkeyCaptureLost(object sender, KeyboardFocusChangedEventArgs e)
        {
            if (!_capturing.HasValue) return;

            var btn = sender as Button;
            if (btn != null && ReferenceEquals(e.NewFocus, btn)) return;   // 焦点还在键位格上

            _capturing = null;
            RefreshHotkeyUi();
        }

        private void OnResetHotkeys(object sender, RoutedEventArgs e)
        {
            Hotkeys.ResetAll();
            _capturing = null;
            RefreshHotkeyUi();
            SetHotkeyHint("已恢复默认快捷键。");
        }

        // ════════════════ 读取 / 写入注册表 ════════════════

        /// <summary>
        /// 把注册表里的全部选项读进 <see cref="AppCore"/>。
        /// <para>
        /// **必须在启动时无条件调用一次**（见 <c>App.LoadOptionsIntoCore</c>），
        /// 不能只靠配置页构造时灌值 —— 配置页是懒加载的（切到「配置」才 new），
        /// 而「启动 → 直接拖入文件 → 开始剪辑」这条路径压根不会碰它。旧工程没这个问题，
        /// 因为它构造函数里立刻 <c>IniCache()</c> 把注册表回填进控件，命令构造时
        /// 直接读 <c>checkBox9.Checked</c> 这类控件状态（永远一致）。
        /// 新版参数集中在 AppCore，就必然要有一次"启动即灌值"。
        /// </para>
        /// 本方法**不碰任何控件**，配置页（可能尚未创建）自己再去读一遍。
        /// </summary>
        public static void LoadOptionsIntoCore(AppCore core)
        {
            if (core == null) return;

            core.FrameFitWindow = AppSettings.GetBool("CHECKBOX1");
            // 日志持久化：沿用旧版 checkBox2 的键（同名同义），别另起新键。
            // 默认开：用户要的是「每条实时落盘、关掉重开还在」。
            core.LogPersist = AppSettings.GetBool("CHECKBOX2", true);
            AppSettings.Delete("LOG_PERSIST");   // R96 一度换过的新键，已回退
            core.RecycleSource = AppSettings.GetBool("CHECKBOX3");
            core.SuffixToMp4 = AppSettings.GetBool("CHECKBOX5");
            core.UniformResolution = AppSettings.GetBool("CHECKBOX6");
            core.SuffixToJpg = AppSettings.GetBool("CHECKBOX7");
            core.M3u8Mode = AppSettings.GetBool("CHECKBOX9");
            core.FastCutEnabled = AppSettings.GetBool("CHECKBOX10");
            core.VideoEncoder = LoadVideoEncoder();
            // R92：画质档位 → 立刻落成 Crf（命令拼装只读 Crf）。「自定义」没有固定值，
            // 保持 AppCore.Crf 的初值 -1 —— 跟旧版「没设过就是 -1」一致。
            core.QualityLevel = LoadQualityLevel();
            core.ApplyQualityLevel();

            // 三个互斥单选：都没存过时按旧版默认「整段重编码」
            bool r1 = AppSettings.GetBool("RADIOBUTTON1");
            bool r2 = AppSettings.GetBool("RADIOBUTTON2");
            bool r3 = AppSettings.GetBool("RADIOBUTTON3");
            if (r1) core.FastCut = FastCutMode.FrameSync;
            else if (r3) core.FastCut = FastCutMode.Smart;
            else if (r2) core.FastCut = FastCutMode.FullEncode;
            else core.FastCut = FastCutMode.FullEncode;

            // 日志 / 图片缓存路径是所有页面共用的静态配置，同样要提前就位，
            // 否则"启动即剪辑"时日志会写到默认路径、设封面会找不到图片。
            string log = AppSettings.GetString("TEXTBOX10");
            if (!string.IsNullOrEmpty(log)) FfmConfig.LOG_PATH = log;

            string pic = AppSettings.GetString("TEXTBOX11");
            if (!string.IsNullOrEmpty(pic)) FfmConfig.PIC_PATH = pic;

            // 「延迟执行」的界面在任务队列页，但它是启动期就该生效的行为开关
            core.DelayedExecute = AppSettings.GetBool("CHECKBOX4");

            // 网络代理：ffmpeg 拉 m3u8 / 网络流全靠它，同属"启动即生效"的静态配置。
            // 只有配置页开关过它，这里必须一并读进来，否则"启动即剪辑"时又会退回不代理。
            FfmConfig.PROXY_ENABLED = AppSettings.GetBool("CHECKBOX13");
            string proxy = AppSettings.GetString("TEXTBOX12");
            FfmConfig.PROXY_URL = string.IsNullOrEmpty(proxy) ? FfmConfig.PROXY_URL_DEFAULT : proxy;

            // 输出文件夹（R106）：同属"启动即生效" —— 「启动 → 直接拖入文件」这条路不会创建配置页，
            // 不在启动时灌好，输出目录就只在打开过配置页之后才生效，典型的"有时灵有时不灵"。
            FfmConfig.OUTPUT_DIR_ENABLED = AppSettings.GetBool("CHECKBOX17");
            FfmConfig.OUTPUT_DIR = AppSettings.GetString("TEXTBOX14") ?? "";

            // 关键帧读取方案：同属"启动即生效"的静态配置 —— 吸附点可能在开配置页之前就被探测，
            // 所以这里必须一并读进来（否则"启动→拖入文件→开吸附"会退回旧方案）。
            FfmConfig.FRAME_READ_MODE = AppSettings.GetInt("FRAME_READ_MODE", FfmConfig.FrameReadLegacy);

            // 「记住拖拽吸附选项」：压缩页在 OnLoaded 时读它决定要不要恢复存档档位，
            // 换视频时也读它决定要不要重置 —— 而这两件事都可能发生在配置页创建之前，
            // 所以同属"启动即生效"，必须在这里灌进 core。
            core.RememberSnap = AppSettings.GetBool("CHECKBOX14");

            // 预览（R60）：降级预览 / 预览缓存 / 缓存目录 —— 同样"启动即生效"，
            // 因为「启动 → 直接拖入文件」这条路根本不会创建配置页。
            core.HeavyPreviewEnabled = AppSettings.GetBool("CHECKBOX15", true);
            core.PreviewCacheEnabled = AppSettings.GetBool("CHECKBOX16", true);
            core.PreviewCacheAllVideos = AppSettings.GetBool("PREVIEW_CACHE_ALL", true);
            // R108：全片内存缓存（勾了以后每部片子载入即整片铺内存）。只读配置，
            // 真正的"这一部要不要铺"由 AppCore.MemoryFullDemand 表达，载入时自动提出。
            core.MemoryFullAuto = AppSettings.GetBool("CHECKBOX18");
            FfmConfig.CACHE_DIR = AppSettings.GetString("TEXTBOX13") ?? "";

            // 预览几何（R62）：宽度 / 预解帧密度 / 解码线程。
            // 兼容 R61 的三档键（PREVIEW_QUALITY 0/1/2 → 640/480/360，PREVIEW_DENSITY 0/1/2 → 4/2/1 帧每秒），
            // 老用户升上来不该凭空掉档。
            int oldQ = AppSettings.GetInt("PREVIEW_QUALITY", -1);
            int width = AppSettings.GetInt("PREVIEW_WIDTH", oldQ < 0 ? FFmpegService.PreviewWidth : (oldQ == 1 ? 480 : (oldQ == 2 ? 360 : FFmpegService.PreviewWidth)));
            // R69：默认 10 帧/秒；11 = 不限（跟视频自身帧率一致）
            int oldD = AppSettings.GetInt("PREVIEW_DENSITY", -1);
            int fps = AppSettings.GetInt("PREVIEW_FPS", oldD < 0 ? AppCore.DefaultPrefetchFps : (oldD == 1 ? 2 : (oldD == 2 ? 1 : 4)));

            // R70：普通视频 / 大视频（降级后）各一套「宽度 / 密度 / 线程」。
            core.NormalPreviewWidth = ClampWidth(width);
            core.NormalPreviewFps = ClampFps(fps);
            core.NormalPreviewThreads = ClampThreads(AppSettings.GetInt("PREVIEW_THREADS", Environment.ProcessorCount));

            // R79：大视频默认从 4fps/4 线程改为 10fps/不限 —— 注册表里残留的旧默认值
            //（=4，说明用户没动过滑块）删键处理，让新默认生效；真改过的值原样保留。
            if (AppSettings.GetInt("HEAVY_FPS", -1) == 4) AppSettings.Delete("HEAVY_FPS");
            if (AppSettings.GetInt("HEAVY_THREADS", -1) == 4) AppSettings.Delete("HEAVY_THREADS");
            core.HeavyPreviewWidth = ClampWidth(AppSettings.GetInt("HEAVY_WIDTH", FFmpegService.PreviewWidth));
            core.HeavyPreviewFps = ClampFps(AppSettings.GetInt("HEAVY_FPS", AppCore.DefaultHeavyFps));
            core.HeavyPreviewThreads = ClampThreads(AppSettings.GetInt("HEAVY_THREADS", AppCore.DefaultHeavyThreads));

            // R72/R73：内存缓存区间（毫秒档位；0=1帧，-1=全片）。普通默认 8 秒 / 大视频默认 2 秒 ——
            // 与 R71 之前写死的预热窗口一致，老用户没动过滑块就是原行为。
            // 🔴 迁移：R72 的旧值是「秒」编码（600=全片、1~599=N 秒）—— 换算成毫秒并吸附到档位表。
            core.NormalMemorySpanMs = LoadMemSpanMs("PREVIEW_MEMSPAN_MS", "PREVIEW_MEMSPAN", AppCore.DefaultNormalMemSpanMs);
            core.HeavyMemorySpanMs = LoadMemSpanMs("HEAVY_MEMSPAN_MS", "HEAVY_MEMSPAN", AppCore.DefaultHeavyMemSpanMs);

            // R73：内存缓存上限（MB，LRU 字节预算）。默认 256MB。
            core.NormalMemoryBudgetMb = ClampMemBudget(AppSettings.GetInt("PREVIEW_MEMBUDGET", AppCore.DefaultMemoryBudgetMb));
            core.HeavyMemoryBudgetMb = ClampMemBudget(AppSettings.GetInt("HEAVY_MEMBUDGET", AppCore.DefaultMemoryBudgetMb));
        }

        /// <summary>
        /// 读「输出编码」（R89，键 <c>VIDEO_ENCODER</c>）。
        /// <para>
        /// 旧版只有一个 <c>CHECKBOX11</c> 勾选框（勾= h264_nvenc，不勾= libx264），
        /// 这里做一次性迁移：勾过的老用户迁成 <c>h264_nvenc</c>，其余走默认「无」。
        /// </para>
        /// 🔴 **迁移后必须删掉 <c>CHECKBOX11</c>**：不删的话它永远躺在注册表里，
        /// 一旦 <c>VIDEO_ENCODER</c> 被「清空配置缓存」删掉，下次启动又会拿旧勾选值把它顶回去
        /// —— 与 R79「缓存区间被复活成全片」是同一个坑。
        /// </summary>
        /// <summary>
        /// 读画质档位（R92）。没存过 → 默认档（= 不指定参数，旧版行为）。
        /// 非法值由 <see cref="QualityCatalog.Find"/> 归一。
        /// </summary>
        private static string LoadQualityLevel()
        {
            string id = AppSettings.GetString("QUALITY_LEVEL");
            if (!string.IsNullOrEmpty(id)) return QualityCatalog.Find(id).Id;
            return QualityCatalog.DefaultId;
        }

        private static string LoadVideoEncoder()
        {
            string id = AppSettings.GetString("VIDEO_ENCODER");
            if (!string.IsNullOrEmpty(id)) return EncoderCatalog.Find(id).Id;   // 顺带把非法值归一

            bool? old = null;
            object raw = AppSettings.Get("CHECKBOX11");
            if (raw != null)
            {
                try { old = Convert.ToBoolean(raw); }
                catch { old = null; }
            }
            string migrated = EncoderCatalog.MigrateFromNvencCheckbox(old);
            AppSettings.Delete("CHECKBOX11");
            if (migrated != null) AppSettings.Set("VIDEO_ENCODER", migrated);
            return migrated ?? EncoderCatalog.DefaultId;
        }

        /// <summary>
        /// 读「内存区间」值（R73 起新键存**毫秒**：0=1帧，-1=全片）。
        /// 旧键（R72，秒编码：0=1帧，600=全片，1~599=N 秒）只做一次性迁移，之后不再读。
        /// </summary>
        private static int LoadMemSpanMs(string newKey, string oldKey, int defMs)
        {
            object fresh = AppSettings.Get(newKey);
            if (fresh != null)
            {
                // R79：新键在，旧键就是垃圾 —— 顺手删掉。不删的话「提交默认值 → 删新键」
                // 之后这里又会拿旧键（R72 秒编码，可能残留 600=全片）重新"迁移"一次，
                // 用户的「缓存区间」就被悄悄改回全片（实测踩过）。
                AppSettings.Delete(oldKey);
                return AppSettings.GetInt(newKey, defMs);
            }
            object legacy = AppSettings.Get(oldKey);
            if (legacy != null)
            {
                int v = AppSettings.GetInt(oldKey, defMs / 1000);
                int ms;
                if (v <= 0) ms = v;                          // 0=1帧（两套同义；-1 只会出现在新键里）
                else if (v >= 600) ms = -1;                  // 旧编码「全片」
                else ms = AppCore.MemorySpanChoices[AppCore.SpanIndexFromMs(v * 1000)];   // 旧秒数 → 吸附档位
                AppSettings.Set(newKey, ms);
                AppSettings.Delete(oldKey);                  // 🔴 迁移完立刻删旧键，杜绝复活
                return ms;
            }
            return defMs;
        }

        /// <summary>内存上限滑块值域（MB）。</summary>
        private static int ClampMemBudget(int mb)
        {
            if (mb < AppCore.MemoryBudgetMinMb) return AppCore.MemoryBudgetMinMb;
            if (mb > AppCore.MemoryBudgetMaxMb) return AppCore.MemoryBudgetMaxMb;
            return mb;
        }

        private static int ClampWidth(int w)
        {
            if (w < 160) return 160;
            if (w > 640) return 640;
            return w;
        }

        private static int ClampFps(int fps)
        {
            if (fps < 1) return 1;
            if (fps > AppCore.PreviewFpsUnlimited) return AppCore.PreviewFpsUnlimited;
            return fps;
        }

        private static int ClampThreads(int n)
        {
            int cores = Environment.ProcessorCount;
            if (cores < 1) cores = 1;
            if (n < 1) return 1;
            if (n > cores) return cores;
            return n;
        }

        /// <summary>
        /// 把「允许加载扩展名（本地 m3u8 专用）」从核心同步到界面（R83）。
        /// 拖入 .m3u8 会自动勾上、拖入其它文件会自动取消，而本页是懒加载且只 new 一次 ——
        /// 每次进配置页同步一次，复选框才不会停在旧值上（与真正生效的行为不一致）。
        /// </summary>
        public void SyncM3u8FromCore()
        {
            bool v = _core.M3u8Mode;
            if (ChkM3u8.IsChecked == v) return;
            ChkM3u8.IsChecked = v;      // 触发 OnOptionChanged → PushToCore（写回同一个值）
        }

        /// <summary>把核心配置回读进本页控件（供 <c>PushToCore</c> 之后同步显示）</summary>
        private void PullFromCore()
        {
            ChkFitWindow.IsChecked = _core.FrameFitWindow;
            ChkLogPersist.IsChecked = _core.LogPersist;
            ChkRecycle.IsChecked = _core.RecycleSource;
            ChkSuffixMp4.IsChecked = _core.SuffixToMp4;
            ChkUniformRes.IsChecked = _core.UniformResolution;
            ChkSuffixJpg.IsChecked = _core.SuffixToJpg;
            ChkM3u8.IsChecked = _core.M3u8Mode;
            ChkFastCut.IsChecked = _core.FastCutEnabled;
            // R89：输出编码（原来这里是个 h264_nvenc 勾选框）
            try { CmbEncoder.SelectedValue = _core.VideoEncoder; } catch { }
            // R92：画质档位跟着 core 的 Crf + 编码族走（压缩页可能刚改过）
            SyncQualityUi();
            ChkRememberSnap.IsChecked = _core.RememberSnap;
            ChkHeavyPreview.IsChecked = _core.HeavyPreviewEnabled;
            ChkHeavyDiskCache.IsChecked = _core.PreviewCacheEnabled;
            ChkNormalDiskCache.IsChecked = _core.PreviewCacheAllVideos;
            ChkFullMemCache.IsChecked = _core.MemoryFullAuto;
            SetPreviewSliders(false, _core.NormalPreviewWidth, _core.NormalPreviewFps, _core.NormalPreviewThreads,
                              _core.NormalMemorySpanMs, _core.NormalMemoryBudgetMb);
            SetPreviewSliders(true, _core.HeavyPreviewWidth, _core.HeavyPreviewFps, _core.HeavyPreviewThreads,
                              _core.HeavyMemorySpanMs, _core.HeavyMemoryBudgetMb);

            RadFrameSync.IsChecked = _core.FastCut == FastCutMode.FrameSync;
            RadSmart.IsChecked = _core.FastCut == FastCutMode.Smart;
            RadFullEncode.IsChecked = _core.FastCut == FastCutMode.FullEncode;

            TxtLogPath.Text = FfmConfig.LOG_PATH;
            TxtPicPath.Text = FfmConfig.PIC_PATH;
            TxtPreviewCache.Text = FfmConfig.CacheDirFull;

            TxtOutputDir.Text = FfmConfig.OUTPUT_DIR;
            ChkOutputDir.IsChecked = FfmConfig.OUTPUT_DIR_ENABLED;
            SyncOutputDirEnabled();

            ChkProxy.IsChecked = FfmConfig.PROXY_ENABLED;
            TxtProxy.Text = FfmConfig.PROXY_URL;

            SetFrameReadRadios(FfmConfig.FRAME_READ_MODE);
        }

        /// <summary>把方案值摆到四个单选框上（纯展示，不落盘）</summary>
        private void SetFrameReadRadios(int mode)
        {
            RadFramePacket.IsChecked = mode == FfmConfig.FrameReadPacket;
            RadFrameStss.IsChecked = mode == FfmConfig.FrameReadStss;
            RadFrameComposite.IsChecked = mode == FfmConfig.FrameReadComposite;
            RadFrameLegacy.IsChecked = !(RadFramePacket.IsChecked == true
                                      || RadFrameStss.IsChecked == true
                                      || RadFrameComposite.IsChecked == true);
        }

        /// <summary>当前界面选中的方案值</summary>
        private int SelectedFrameReadMode()
        {
            if (RadFramePacket.IsChecked == true) return FfmConfig.FrameReadPacket;
            if (RadFrameStss.IsChecked == true) return FfmConfig.FrameReadStss;
            if (RadFrameComposite.IsChecked == true) return FfmConfig.FrameReadComposite;
            return FfmConfig.FrameReadLegacy;
        }

        private void Load()
        {
            // 控件显示以 AppCore 为准 —— AppCore 在启动时已经由 LoadOptionsIntoCore 灌好，
            // 配置页只负责把这些值摆到界面上，避免"两处各读一遍注册表"造成不一致。
            LoadOptionsIntoCore(_core);
            PullFromCore();
        }

        private void PushToCore()
        {
            _core.FrameFitWindow = ChkFitWindow.IsChecked == true;
            _core.LogPersist = ChkLogPersist.IsChecked == true;
            _core.RecycleSource = ChkRecycle.IsChecked == true;
            _core.SuffixToMp4 = ChkSuffixMp4.IsChecked == true;
            _core.UniformResolution = ChkUniformRes.IsChecked == true;
            _core.SuffixToJpg = ChkSuffixJpg.IsChecked == true;
            _core.M3u8Mode = ChkM3u8.IsChecked == true;
            _core.FastCutEnabled = ChkFastCut.IsChecked == true;
            // R92：先换编码（内部按旧档位重算 Crf），再落档位（同一个档位再算一次，幂等）
            _core.SetVideoEncoder(EncoderCatalog.Find(CmbEncoder.SelectedValue as string).Id);
            string qid = CmbQuality.SelectedValue as string;
            if (!string.IsNullOrEmpty(qid)) _core.SetQualityLevel(qid);
            _core.RememberSnap = ChkRememberSnap.IsChecked == true;
            _core.HeavyPreviewEnabled = ChkHeavyPreview.IsChecked != false;
            _core.PreviewCacheEnabled = ChkHeavyDiskCache.IsChecked != false;       // 大视频磁盘缓存
            _core.PreviewCacheAllVideos = ChkNormalDiskCache.IsChecked != false;    // 普通视频磁盘缓存
            _core.MemoryFullAuto = ChkFullMemCache.IsChecked == true;              // R108 全片内存缓存
            _core.NormalPreviewWidth = (int)Math.Round(SldNormalWidth.Value);
            _core.NormalPreviewFps = (int)Math.Round(SldNormalFps.Value);
            _core.NormalPreviewThreads = (int)Math.Round(SldNormalThreads.Value);
            // R73：滑块上摆的是「档位下标」，核心里存的是毫秒（0=1帧，-1=全片）
            _core.NormalMemorySpanMs = AppCore.SpanMsFromIndex((int)Math.Round(SldNormalMemSpan.Value));
            _core.NormalMemoryBudgetMb = (int)Math.Round(SldNormalMemBudget.Value);
            _core.HeavyPreviewWidth = (int)Math.Round(SldHeavyWidth.Value);
            _core.HeavyPreviewFps = (int)Math.Round(SldHeavyFps.Value);
            _core.HeavyPreviewThreads = (int)Math.Round(SldHeavyThreads.Value);
            _core.HeavyMemorySpanMs = AppCore.SpanMsFromIndex((int)Math.Round(SldHeavyMemSpan.Value));
            _core.HeavyMemoryBudgetMb = (int)Math.Round(SldHeavyMemBudget.Value);

            if (RadFrameSync.IsChecked == true) _core.FastCut = FastCutMode.FrameSync;
            else if (RadSmart.IsChecked == true) _core.FastCut = FastCutMode.Smart;
            else _core.FastCut = FastCutMode.FullEncode;

            // 代理不挂在 AppCore 上（FFmpegService 要能直接读，不能反向依赖 core），
            // 走 FfmConfig 静态项 —— 和 LOG_PATH / PIC_PATH 同一个套路。
            FfmConfig.PROXY_ENABLED = ChkProxy.IsChecked == true;
            string proxyText = TxtProxy.Text == null ? "" : TxtProxy.Text.Trim();
            FfmConfig.PROXY_URL = proxyText.Length == 0 ? FfmConfig.PROXY_URL_DEFAULT : proxyText;

            // 输出文件夹（R106）：静态配置，和代理同一个套路（压缩页/命令构造要能直接读）
            FfmConfig.OUTPUT_DIR_ENABLED = ChkOutputDir.IsChecked == true;
            FfmConfig.OUTPUT_DIR = TxtOutputDir.Text == null ? "" : TxtOutputDir.Text.Trim();

            FfmConfig.FRAME_READ_MODE = SelectedFrameReadMode();
        }

        private void OnOptionChanged(object sender, RoutedEventArgs e)
        {
            if (_loading) return;

            AppSettings.Set("CHECKBOX1", ChkFitWindow.IsChecked == true);
            AppSettings.Set("CHECKBOX2", ChkLogPersist.IsChecked == true);
            AppSettings.Set("CHECKBOX3", ChkRecycle.IsChecked == true);
            AppSettings.Set("CHECKBOX5", ChkSuffixMp4.IsChecked == true);
            AppSettings.Set("CHECKBOX6", ChkUniformRes.IsChecked == true);
            AppSettings.Set("CHECKBOX7", ChkSuffixJpg.IsChecked == true);
            AppSettings.Set("CHECKBOX9", ChkM3u8.IsChecked == true);
            AppSettings.Set("CHECKBOX10", ChkFastCut.IsChecked == true);
            // CHECKBOX11（旧版 h264_nvenc 勾选框）已废弃 → 迁到 VIDEO_ENCODER，见 LoadVideoEncoder
            AppSettings.Set("VIDEO_ENCODER", EncoderCatalog.Find(CmbEncoder.SelectedValue as string).Id);
            // R92：画质档位（「自定义」也存 —— 重启后由它决定不去覆盖手填的数字）
            string qid = CmbQuality.SelectedValue as string;
            if (!string.IsNullOrEmpty(qid)) AppSettings.Set("QUALITY_LEVEL", QualityCatalog.Find(qid).Id);
            AppSettings.Set("CHECKBOX13", ChkProxy.IsChecked == true);
            AppSettings.Set("CHECKBOX14", ChkRememberSnap.IsChecked == true);
            // R106：输出文件夹开关（路径本身在 OnOutputDirChanged 里逐字落盘）
            AppSettings.Set("CHECKBOX17", ChkOutputDir.IsChecked == true);
            SyncOutputDirEnabled();
            // R108：全片内存缓存（开关本身持久化；当前视频立刻开铺 / 停铺见下面的 ApplyMemoryFullAuto）
            AppSettings.Set("CHECKBOX18", ChkFullMemCache.IsChecked == true);
            AppSettings.Set("CHECKBOX15", ChkHeavyPreview.IsChecked != false);
            // 两个磁盘缓存开关各管各的：CHECKBOX16=大视频，PREVIEW_CACHE_ALL=普通视频（R72 起互相独立）
            AppSettings.Set("CHECKBOX16", ChkHeavyDiskCache.IsChecked != false);
            if (ChkNormalDiskCache.IsChecked != false) AppSettings.Delete("PREVIEW_CACHE_ALL");
            else AppSettings.Set("PREVIEW_CACHE_ALL", false);

            // 取消「记住拖拽吸附选项」时顺手清掉档位存档 —— 不记住就该真的不记住，
            // 否则下次重新勾选会冒出一个"上次的幽灵档位"（压缩页只在勾选时才读它）。
            if (ChkRememberSnap.IsChecked != true) AppSettings.Delete("SNAP_MODE");

            PushToCore();

            // 这两个开关要立刻影响正在跑的策略（不必重开程序 / 换视频）
            if (ReferenceEquals(sender, ChkHeavyPreview) || ReferenceEquals(sender, ChkHeavyDiskCache)
                || ReferenceEquals(sender, ChkNormalDiskCache))
                _core.ApplyPreviewSettings();
            // R108：全片内存缓存 —— 当前视频立刻开铺 / 停铺（没视频时只记着，载入后自动生效）
            if (ReferenceEquals(sender, ChkFullMemCache))
                _core.ApplyMemoryFullAuto();

            OptionsChanged?.Invoke();
        }

        /// <summary>
        /// 输出编码下拉（R89）。和勾选框走同一条落盘路径：写注册表 → PushToCore → 通知外部。
        /// **不重抓预览**：预览始终是 mjpeg 抓帧，跟成品编码器无关（旧版勾 h264_nvenc 也不影响）。
        /// </summary>
        private void OnEncoderChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            OnOptionChanged(sender, e);
            // 换编码时档位不变、数值重算 —— 但同一个数字在不同编码族上落点不同
            // （23 在 h264 是「高画质」、在 hevc 是「极高画质」），换算后要重刷选中项
            SyncQualityUi();
        }

        /// <summary>
        /// 画质档位下拉（R92）。写回 core 后 <see cref="AppCore.Crf"/> 会变成该档在当前编码上的值，
        /// 压缩页的「码率系数」随之更新。
        /// </summary>
        private void OnQualityChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            OnOptionChanged(sender, e);
        }

        /// <summary>
        /// 压缩页改了编码 / 画质后回灌本页下拉（R92）。配置页懒加载、只 new 一次，
        /// 切入本页时调一次即可（与 <c>SyncM3u8FromCore</c> 同款）。
        /// </summary>
        public void SyncQualityFromCore()
        {
            bool was = _loading;
            _loading = true;
            try { CmbEncoder.SelectedValue = _core.VideoEncoder; } catch { }
            finally { _loading = was; }
            SyncQualityUi();
        }

        /// <summary>把 core 的 Crf + 编码族映射成下拉选中项（必要时临时挂上「自定义」）</summary>
        private void SyncQualityUi()
        {
            var q = QualityCatalog.Match((int)Math.Round(_core.Crf), _core.OutputCodecFamily);
            bool was = _loading;
            _loading = true;
            try
            {
                bool hasCustom = _qualityItems.Contains(QualityCatalog.Custom);
                if (q.IsCustom && !hasCustom) _qualityItems.Add(QualityCatalog.Custom);
                else if (!q.IsCustom && hasCustom) _qualityItems.Remove(QualityCatalog.Custom);
                CmbQuality.SelectedValue = q.Id;
            }
            finally { _loading = was; }
        }

        /// <summary>
        /// 「开启快速剪辑」开关。对齐旧版 <c>checkBox10_CheckedChanged</c>：
        /// 取消勾选时把三种方式一并取消（旧版是 radioButton1/2/3.Checked = false）。
        /// </summary>
        private void OnFastCutToggle(object sender, RoutedEventArgs e)
        {
            if (_loading) return;

            if (ChkFastCut.IsChecked != true)
            {
                _loading = true;
                RadFrameSync.IsChecked = false;
                RadFullEncode.IsChecked = false;
                RadSmart.IsChecked = false;
                _loading = false;

                AppSettings.Set("RADIOBUTTON1", false);
                AppSettings.Set("RADIOBUTTON2", false);
                AppSettings.Set("RADIOBUTTON3", false);
            }

            OnOptionChanged(sender, e);
        }

        private void OnFastCutChanged(object sender, RoutedEventArgs e)
        {
            if (_loading) return;

            // 开关与方式同属一个模块、两向联动：选中任一方式即自动勾上「开启快速剪辑」
            bool anyPicked = RadFrameSync.IsChecked == true
                          || RadFullEncode.IsChecked == true
                          || RadSmart.IsChecked == true;
            if (anyPicked && ChkFastCut.IsChecked != true)
                ChkFastCut.IsChecked = true;   // 触发 OnFastCutToggle → 落盘 CHECKBOX10

            AppSettings.Set("RADIOBUTTON1", RadFrameSync.IsChecked == true);
            AppSettings.Set("RADIOBUTTON2", RadFullEncode.IsChecked == true);
            AppSettings.Set("RADIOBUTTON3", RadSmart.IsChecked == true);

            PushToCore();
            OptionsChanged?.Invoke();
        }

        private void OnLogPathChanged(object sender, TextChangedEventArgs e)
        {
            if (_loading) return;
            string value = TxtLogPath.Text.Trim();

            if (value.Length == 0 || FfmConfig.LOG_PATH_DEFAULT.Equals(value))
            {
                AppSettings.Delete("TEXTBOX10");
                FfmConfig.LOG_PATH = FfmConfig.LOG_PATH_DEFAULT;
            }
            else
            {
                AppSettings.Set("TEXTBOX10", value);
                FfmConfig.LOG_PATH = value;
            }
        }

        private void OnPicPathChanged(object sender, TextChangedEventArgs e)
        {
            if (_loading) return;
            string value = TxtPicPath.Text.Trim();

            if (value.Length == 0 || FfmConfig.PIC_PATH_DEFAULT.Equals(value))
            {
                AppSettings.Delete("TEXTBOX11");
                FfmConfig.PIC_PATH = FfmConfig.PIC_PATH_DEFAULT;
            }
            else
            {
                AppSettings.Set("TEXTBOX11", value);
                FfmConfig.PIC_PATH = value;
            }
        }

        // ════════════════ 输出文件夹（R106）════════════════

        /// <summary>
        /// 「输出文件夹」路径框。空串就删键（回车到默认=不生效），否则原样落盘。
        /// 每敲一个字都会通知压缩页重算目标框 —— 那里只做一次字符串拼接 + 一次 SetText，
        /// 比"改完要切页才生效"符合直觉。
        /// </summary>
        private void OnOutputDirChanged(object sender, TextChangedEventArgs e)
        {
            SyncOutputDirEnabled();
            if (_loading) return;

            string value = TxtOutputDir.Text == null ? "" : TxtOutputDir.Text.Trim();
            if (value.Length == 0) AppSettings.Delete("TEXTBOX14");
            else AppSettings.Set("TEXTBOX14", value);
            FfmConfig.OUTPUT_DIR = value;

            OptionsChanged?.Invoke();
        }

        /// <summary>
        /// 勾选框 = 总开关：**启用才让路径框可用**，禁用时整块灰掉（"去掉勾选框禁用、勾起来启用"）。
        /// 路径本身保留，重新勾上不用再填一遍。
        /// </summary>
        private void SyncOutputDirEnabled()
        {
            bool on = ChkOutputDir.IsChecked == true;
            TxtOutputDir.IsEnabled = on;
            TxtOutputDir.Opacity = on ? 1.0 : 0.55;
        }

        private void OnOutputDirDragOver(object sender, DragEventArgs e)
        {
            FileDropHelper.PreviewDragOver(e);
        }

        private void OnOutputDirDrop(object sender, DragEventArgs e)
        {
            if (TxtOutputDir.IsEnabled == false) return;
            // 拖的是文件夹 → 填文件夹；拖的是文件 → 填它所在目录（见 FileDropHelper.DropFolderToBox）
            FileDropHelper.DropFolderToBox(TxtOutputDir, e);
        }

        /// <summary>
        /// 代理地址文本框。留空或写回默认值就删键（回到 <see cref="FfmConfig.PROXY_URL_DEFAULT"/>），
        /// 与日志 / 图片路径同一套写法。
        /// </summary>
        private void OnProxyChanged(object sender, TextChangedEventArgs e)
        {
            if (_loading) return;
            string value = TxtProxy.Text == null ? "" : TxtProxy.Text.Trim();

            if (value.Length == 0 || FfmConfig.PROXY_URL_DEFAULT.Equals(value))
                AppSettings.Delete("TEXTBOX12");
            else
                AppSettings.Set("TEXTBOX12", value);

            PushToCore();
        }

        /// <summary>
        /// 帧读取方案（四选一）。落盘 + 写进 FfmConfig 静态项 —— 探测在 MediaProbeService 里做，
        /// 它不依赖 AppCore，所以走 FfmConfig 这条和代理同一套的路子。
        /// 选「旧方案」就删键，保持与"从没设置过"完全一致。
        /// </summary>
        private void OnFrameReadChanged(object sender, RoutedEventArgs e)
        {
            if (_loading) return;

            int mode = SelectedFrameReadMode();
            if (mode == FfmConfig.FrameReadLegacy) AppSettings.Delete("FRAME_READ_MODE");
            else AppSettings.Set("FRAME_READ_MODE", mode);

            FfmConfig.FRAME_READ_MODE = mode;
            OptionsChanged?.Invoke();
        }

        // ── 预览三个滑块（宽度 / 预解帧密度 / 解码线程）────────────────────────────
        //
        // 全是连续量，拖动途中**只改标签**，停手 250ms 才落盘 + 重建缓存：
        // 每挪一格就 ApplyPreviewSettings() 一次会不停取消预解码、清缓存，反而更卡。

        /// <summary>初始化滑块上限（解码线程 = 当前机器的逻辑核数，拉满即「不限」）。</summary>
        private void SetupPreviewSliders()
        {
            int cores = Environment.ProcessorCount;
            if (cores < 1) cores = 1;
            SldNormalThreads.Maximum = cores;
            SldHeavyThreads.Maximum = cores;

            // R75：区间滑块的上限跟着核心的档位表走（0=1帧，1..表长=档位，表长+1=全片）——
            // XAML 里写死 21 是 R73 的旧表长，R74 删 7s/9s 后没改 → 末尾出现三个「全片」。
            // 从这里同步以后再删档位也不会脱节。
            int spanMax = AppCore.MemorySpanChoices.Length + 1;
            SldNormalMemSpan.Maximum = spanMax;
            SldHeavyMemSpan.Maximum = spanMax;

            _previewSliderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _previewSliderTimer.Tick += (s, e) =>
            {
                _previewSliderTimer.Stop();
                if (!_previewSliderDirty) return;
                _previewSliderDirty = false;
                CommitPreviewSliders();
            };
        }

        /// <summary>
        /// 把一套参数摆到对应那五个滑块上（纯展示）。<paramref name="heavy"/> = 大视频那套。
        /// <paramref name="memSpanMs"/> 是毫秒（0=1帧，-1=全片），滑块上摆的是它的档位下标。
        /// </summary>
        private void SetPreviewSliders(bool heavy, int width, int fps, int threads, int memSpanMs, int memBudgetMb)
        {
            Slider sw = heavy ? SldHeavyWidth : SldNormalWidth;
            Slider sf = heavy ? SldHeavyFps : SldNormalFps;
            Slider st = heavy ? SldHeavyThreads : SldNormalThreads;
            Slider sm = heavy ? SldHeavyMemSpan : SldNormalMemSpan;
            Slider sb = heavy ? SldHeavyMemBudget : SldNormalMemBudget;
            sw.Value = ClampWidth(width);
            sf.Value = ClampFps(fps);
            st.Value = Math.Min(st.Maximum, ClampThreads(threads));
            sm.Value = AppCore.SpanIndexFromMs(memSpanMs);
            sb.Value = ClampMemBudget(memBudgetMb);
            RefreshPreviewValueLabels();
        }

        /// <summary>滑块右侧的实时读数（拖动时就跟着变）。</summary>
        private void RefreshPreviewValueLabels()
        {
            RefreshPreviewValueLabel(LblNormalWidth, LblNormalFps, LblNormalThreads, LblNormalMemSpan, LblNormalMemBudget,
                                     SldNormalWidth, SldNormalFps, SldNormalThreads, SldNormalMemSpan, SldNormalMemBudget);
            RefreshPreviewValueLabel(LblHeavyWidth, LblHeavyFps, LblHeavyThreads, LblHeavyMemSpan, LblHeavyMemBudget,
                                     SldHeavyWidth, SldHeavyFps, SldHeavyThreads, SldHeavyMemSpan, SldHeavyMemBudget);
        }

        private static void RefreshPreviewValueLabel(TextBlock lw, TextBlock lf, TextBlock lt, TextBlock lm, TextBlock lb2,
                                                     Slider sw, Slider sf, Slider st, Slider sm, Slider sb)
        {
            lw.Text = (int)Math.Round(sw.Value) + " 宽";

            int fps = (int)Math.Round(sf.Value);
            lf.Text = fps >= AppCore.PreviewFpsUnlimited ? "不限" : fps + " 帧/秒";

            int th = (int)Math.Round(st.Value);
            int cores = (int)Math.Round(st.Maximum);
            lt.Text = th >= cores ? "不限" : th + " 线程";

            // 内存区间：滑块上是档位下标，读数直接问核心的档位表
            lm.Text = AppCore.SpanLabelOfIndex((int)Math.Round(sm.Value));

            lb2.Text = (int)Math.Round(sb.Value) + " MB";
        }

        private void OnPreviewSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            // XAML 解析期就会触发：Minimum/TickFrequency 赋值会 Coerce 出一次 ValueChanged，
            // 那一刻后面的兄弟控件（标签 / 下一个滑块）还没创建 → 必须**二十个都查**，只看一个必崩。
            if (SldNormalWidth == null || SldNormalFps == null || SldNormalThreads == null || SldNormalMemSpan == null || SldNormalMemBudget == null
                || LblNormalWidth == null || LblNormalFps == null || LblNormalThreads == null || LblNormalMemSpan == null || LblNormalMemBudget == null
                || SldHeavyWidth == null || SldHeavyFps == null || SldHeavyThreads == null || SldHeavyMemSpan == null || SldHeavyMemBudget == null
                || LblHeavyWidth == null || LblHeavyFps == null || LblHeavyThreads == null || LblHeavyMemSpan == null || LblHeavyMemBudget == null) return;

            RefreshPreviewValueLabels();
            if (_loading) return;

            _previewSliderDirty = true;
            if (_previewSliderTimer != null)
            {
                _previewSliderTimer.Stop();
                _previewSliderTimer.Start();          // 停手 250ms 后才真正生效
            }
        }

        /// <summary>
        /// 「恢复默认」：两套参数一起回到默认（普通 640/10/不限/内存 8 秒/256MB；大视频 640/10/不限/内存 2 秒/256MB），
        /// 并立刻落盘 + 重铺。与「清空配置缓存」不同 —— 只动这十个值，别的选项一个不碰。
        /// </summary>
        private void OnPreviewDefaults(object sender, RoutedEventArgs e)
        {
            SetPreviewSliders(false, FFmpegService.PreviewWidth, AppCore.DefaultPrefetchFps, Environment.ProcessorCount,
                              AppCore.DefaultNormalMemSpanMs, AppCore.DefaultMemoryBudgetMb);
            SetPreviewSliders(true, FFmpegService.PreviewWidth, AppCore.DefaultHeavyFps, AppCore.DefaultHeavyThreads,
                              AppCore.DefaultHeavyMemSpanMs, AppCore.DefaultMemoryBudgetMb);

            // 拖拽条自己会排一次 250ms 的延迟提交；这里直接提交，顺手把那次掐掉
            _previewSliderDirty = false;
            if (_previewSliderTimer != null) _previewSliderTimer.Stop();

            if (_loading) return;
            CommitPreviewSliders();
            SetHotkeyHint("预览设置已恢复默认：普通 640 宽 · 10 帧每秒 · 线程不限 · 缓存区间 8 秒 · 256MB；大视频 640 宽 · 10 帧每秒 · 线程不限 · 缓存区间 2 秒 · 256MB。");
        }

        /// <summary>把两套滑块的值落盘并让核心按新设置重铺。</summary>
        private void CommitPreviewSliders()
        {
            int nw = (int)Math.Round(SldNormalWidth.Value);
            int nf = (int)Math.Round(SldNormalFps.Value);
            int nt = (int)Math.Round(SldNormalThreads.Value);
            int nm = AppCore.SpanMsFromIndex((int)Math.Round(SldNormalMemSpan.Value));   // 档位下标 → 毫秒
            int nb = (int)Math.Round(SldNormalMemBudget.Value);
            int hw = (int)Math.Round(SldHeavyWidth.Value);
            int hf = (int)Math.Round(SldHeavyFps.Value);
            int ht = (int)Math.Round(SldHeavyThreads.Value);
            int hm = AppCore.SpanMsFromIndex((int)Math.Round(SldHeavyMemSpan.Value));
            int hb = (int)Math.Round(SldHeavyMemBudget.Value);
            int cores = Environment.ProcessorCount;
            if (cores < 1) cores = 1;

            // 等于默认值就删键 —— 与旧工程「没设过」保持完全一致。
            // 🔴 R79：删「区间」新键时必须把 R72 旧秒编码键**一起删** —— 否则下次启动
            // LoadMemSpanMs 找不到新键会拿旧键重新"迁移"，残留的 600（旧编码全片）
            // 会把用户设好的默认值复活成「全片」（实测踩过）。
            if (nw == FFmpegService.PreviewWidth) AppSettings.Delete("PREVIEW_WIDTH");
            else AppSettings.Set("PREVIEW_WIDTH", nw);
            if (nf == AppCore.DefaultPrefetchFps) AppSettings.Delete("PREVIEW_FPS");
            else AppSettings.Set("PREVIEW_FPS", nf);
            if (nt == cores) AppSettings.Delete("PREVIEW_THREADS");
            else AppSettings.Set("PREVIEW_THREADS", nt);
            if (nm == AppCore.DefaultNormalMemSpanMs) { AppSettings.Delete("PREVIEW_MEMSPAN_MS"); AppSettings.Delete("PREVIEW_MEMSPAN"); }
            else AppSettings.Set("PREVIEW_MEMSPAN_MS", nm);
            if (nb == AppCore.DefaultMemoryBudgetMb) AppSettings.Delete("PREVIEW_MEMBUDGET");
            else AppSettings.Set("PREVIEW_MEMBUDGET", nb);

            if (hw == FFmpegService.PreviewWidth) AppSettings.Delete("HEAVY_WIDTH");
            else AppSettings.Set("HEAVY_WIDTH", hw);
            if (hf == AppCore.DefaultHeavyFps) AppSettings.Delete("HEAVY_FPS");
            else AppSettings.Set("HEAVY_FPS", hf);
            if (ht == cores) AppSettings.Delete("HEAVY_THREADS");
            else AppSettings.Set("HEAVY_THREADS", ht);
            if (hm == AppCore.DefaultHeavyMemSpanMs) { AppSettings.Delete("HEAVY_MEMSPAN_MS"); AppSettings.Delete("HEAVY_MEMSPAN"); }
            else AppSettings.Set("HEAVY_MEMSPAN_MS", hm);
            if (hb == AppCore.DefaultMemoryBudgetMb) AppSettings.Delete("HEAVY_MEMBUDGET");
            else AppSettings.Set("HEAVY_MEMBUDGET", hb);

            if (_core.NormalPreviewWidth == nw && _core.NormalPreviewFps == nf && _core.NormalPreviewThreads == nt
                && _core.NormalMemorySpanMs == nm && _core.NormalMemoryBudgetMb == nb
                && _core.HeavyPreviewWidth == hw && _core.HeavyPreviewFps == hf && _core.HeavyPreviewThreads == ht
                && _core.HeavyMemorySpanMs == hm && _core.HeavyMemoryBudgetMb == hb)
                return;

            _core.NormalPreviewWidth = nw;
            _core.NormalPreviewFps = nf;
            _core.NormalPreviewThreads = nt;
            _core.NormalMemorySpanMs = nm;
            _core.NormalMemoryBudgetMb = nb;
            _core.HeavyPreviewWidth = hw;
            _core.HeavyPreviewFps = hf;
            _core.HeavyPreviewThreads = ht;
            _core.HeavyMemorySpanMs = hm;
            _core.HeavyMemoryBudgetMb = hb;
            _core.ApplyPreviewSettings();
            OptionsChanged?.Invoke();
        }

        /// <summary>
        /// 预览缓存目录。留空或写回默认值就删键（回到「日志同级的 cache 文件夹」），
        /// 与日志 / 图片路径同一套写法；改完立刻让核心重建索引。
        /// </summary>
        private void OnPreviewCachePathChanged(object sender, TextChangedEventArgs e)
        {
            if (_loading) return;
            string value = TxtPreviewCache.Text == null ? "" : TxtPreviewCache.Text.Trim();

            if (value.Length == 0 || FfmConfig.CacheDirDefaultFull.Equals(value, StringComparison.OrdinalIgnoreCase))
            {
                AppSettings.Delete("TEXTBOX13");
                FfmConfig.CACHE_DIR = "";
            }
            else
            {
                AppSettings.Set("TEXTBOX13", value);
                FfmConfig.CACHE_DIR = value;
            }

            _core.ApplyPreviewSettings();
        }

        /// <summary>清空磁盘预览缓存（只删 cache 目录里的 jpg，不碰别的文件）。</summary>
        private void OnClearPreviewCache(object sender, RoutedEventArgs e)
        {
            var r = MessageBox.Show("确定要清空预览缓存吗？\r\n（只删除缓存目录里的预览图片，不影响视频与配置）",
                "确认", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (r != MessageBoxResult.OK) return;

            int n = _core.ClearPreviewDiskCache();
            SetHotkeyHint("已清空预览缓存：" + n + " 张预览图。");
            if (_core.HeavyPreview) _core.ApplyPreviewSettings();   // 重新开始铺
        }

        private void OnClearCache(object sender, RoutedEventArgs e)
        {
            var r = MessageBox.Show("确定要清空全部配置缓存吗？\r\n（注册表 HKCU\\ffmSettings 将被删除，界面将恢复默认）",
                "确认", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (r != MessageBoxResult.OK) return;

            AppSettings.DeleteAll();
            Hotkeys.Load();   // 注册表已清空，内存里的键位表也要跟着回到默认

            _loading = true;
            ChkFitWindow.IsChecked = false;
            ChkLogPersist.IsChecked = true;     // 日志持久化默认开
            ChkRecycle.IsChecked = false;
            ChkSuffixMp4.IsChecked = false;
            ChkUniformRes.IsChecked = false;
            ChkSuffixJpg.IsChecked = false;
            ChkM3u8.IsChecked = false;
            ChkFastCut.IsChecked = false;
            CmbEncoder.SelectedValue = EncoderCatalog.DefaultId;   // R100：输出编码回默认「无（不传参数）」
            CmbQuality.SelectedValue = QualityCatalog.DefaultId;   // R92：画质回「编码默认」（= 不指定参数）
            ChkRememberSnap.IsChecked = false;
            ChkProxy.IsChecked = false;
            ChkHeavyPreview.IsChecked = true;
            ChkHeavyDiskCache.IsChecked = true;
            ChkNormalDiskCache.IsChecked = true;
            SetPreviewSliders(false, FFmpegService.PreviewWidth, AppCore.DefaultPrefetchFps, Environment.ProcessorCount,
                              AppCore.DefaultNormalMemSpanMs, AppCore.DefaultMemoryBudgetMb);
            SetPreviewSliders(true, FFmpegService.PreviewWidth, AppCore.DefaultHeavyFps, AppCore.DefaultHeavyThreads,
                              AppCore.DefaultHeavyMemSpanMs, AppCore.DefaultMemoryBudgetMb);
            RadFullEncode.IsChecked = true;
            RadFrameLegacy.IsChecked = true;
            FfmConfig.LOG_PATH = FfmConfig.LOG_PATH_DEFAULT;
            FfmConfig.PIC_PATH = FfmConfig.PIC_PATH_DEFAULT;
            FfmConfig.PROXY_ENABLED = false;
            FfmConfig.PROXY_URL = FfmConfig.PROXY_URL_DEFAULT;
            FfmConfig.FRAME_READ_MODE = FfmConfig.FrameReadLegacy;
            FfmConfig.CACHE_DIR = "";
            _core.NormalPreviewWidth = FFmpegService.PreviewWidth;
            _core.NormalPreviewFps = AppCore.DefaultPrefetchFps;
            _core.NormalPreviewThreads = Environment.ProcessorCount;
            _core.NormalMemorySpanMs = AppCore.DefaultNormalMemSpanMs;
            _core.NormalMemoryBudgetMb = AppCore.DefaultMemoryBudgetMb;
            _core.HeavyPreviewWidth = FFmpegService.PreviewWidth;
            _core.HeavyPreviewFps = AppCore.DefaultHeavyFps;
            _core.HeavyPreviewThreads = AppCore.DefaultHeavyThreads;
            _core.HeavyMemorySpanMs = AppCore.DefaultHeavyMemSpanMs;
            _core.HeavyMemoryBudgetMb = AppCore.DefaultMemoryBudgetMb;
            // 输出编码（R89）：下拉已复位成默认，PushToCore 会把 _core / 注册表一起同步
            TxtPreviewCache.Text = FfmConfig.CacheDirFull;
            TxtLogPath.Text = FfmConfig.LOG_PATH;
            TxtPicPath.Text = FfmConfig.PIC_PATH;
            TxtProxy.Text = FfmConfig.PROXY_URL;
            _loading = false;

            _capturing = null;
            RefreshHotkeyUi();
            SetHotkeyHint("");

            PushToCore();
            OptionsChanged?.Invoke();
        }
    }
}
