using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Ffm.Models;
using Ffm.Services;
using Ffm.Views;
using Microsoft.Win32;

namespace Ffm
{
    public partial class MainWindow : Window
    {
        private readonly AppCore _core = AppCore.Instance;

        // 页面（懒加载后缓存，保留各自的输入状态）
        private CompressView _compress;
        private BatchView _batch;
        private QueueView _queue;
        private VmafView _vmafView;      // R93：画质评估
        private ConfigView _config;
        private LogView _log;
        private CommandView _command;
        private string _currentPage;
        private readonly string _initialFile;

        // 预览与取点
        private BitmapSource _frame;
        private double _scale = 1;
        private bool _picking;
        private bool _moved;
        private Point _pickOrigin;

        // 预览「处理中」转圈：载入探测立刻显示；抓帧那一路只有「停稳后还没等到图」才会报忙碌
        // （AppCore.ArmBusyIfSettled 已经把拖动途中的举手全滤掉了），这里的短延时纯粹是防抖，
        // 免得一次一两百毫秒的抓帧闪一下遮罩。
        private readonly DispatcherTimer _busyDelay;
        private bool _mediaLoading;
        private bool _previewCapturing;

        // 截点列表：原始截点是扁平的时间串，列表按「一段一行」显示，所以这里维护打包后的行
        private readonly ObservableCollection<SliceRow> _sliceRows = new ObservableCollection<SliceRow>();

        // 截点行拖拽重排：按下时记起点与源行，移动超过阈值才真的起拖
        private const string SliceRowDragFormat = "FfmSliceRowIndex";
        private Point _sliceDragStart;
        private int _sliceDragIndex = -1;

        // ── 截点「单点选中」↔ 时间轴「借用」编辑会话 ───────────────────────
        //
        // 点某行的起点 / 终点格 = 把左侧时间轴的对应游标**借来**改这个时间点：
        //   ① 进入时把时间轴当前的起点 / 终点值备份下来，游标跳到该截点的时间；
        //   ② 借用期间拖游标（含键盘微调、时间框输入、滚轮调值）都实时回写进截点；
        //   ③ 退出（再点一次该格，或列表结构变了）时把时间轴**原样还回去** ——
        //      截点的新时间保留，时间轴回到选中前的进度。
        // 会话内换格子（点另一格）只挪高亮，备份值仍是**最初**那一份，
        // 所以最终还回去的永远是「用户进入编辑之前」的进度，而不是上一次切换时的。
        private SliceRow _ptEditRow;      // 正在被编辑的那一行
        private bool _ptEditIsEnd;        // 选中的是终点格（false = 起点格）；只决定回写哪一端，不决定借哪个游标
        private bool _ptEditActive;       // 是否处于借用会话中
        private bool _ptEditSuppress;     // 是代码在设时间轴的值 → 不算「用户改了游标」
        private bool _ptEditWriting;      // 是我们在写 SlicePoints → 不要让重建冲掉会话
        private double _ptEditBackupV1;
        private double _ptEditBackupV2;
        private bool _ptEditHooked;       // 已挂上时间轴事件（压缩页是懒加载的）

        public MainWindow() : this(null) { }

        public MainWindow(string initialFile, string initialPage = null)
        {
            _initialFile = initialFile;
            InitializeComponent();

            SourceInitialized += OnSourceInitialized;
            StateChanged += OnStateChanged;

            // ← / → 逐帧微调的兜底：焦点还没落进页面时（例如刚启动、焦点还在窗口上），
            // 页面自己的 PreviewKeyDown 收不到，得由窗口先接一手。
            PreviewKeyDown += OnWindowPreviewKeyDown;
            // R81：松键才补精确帧（按住期间走旧方案，免得每步一次帧精确 seek 把闸门占死）
            PreviewKeyUp += OnWindowPreviewKeyUp;

            _busyDelay = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _busyDelay.Tick += (s, e) => { _busyDelay.Stop(); ShowPreviewBusy(true); };

            _core.ProgressChanged += OnProgress;
            _core.StatusChanged += OnStatus;
            _core.PreviewFrameReady += OnPreviewFrame;
            _core.VideoLoaded += OnVideoLoaded;
            _core.CropChanged += UpdateCropOverlay;
            _core.SelectionChanged += OnSelectionChanged;
            _core.MediaLoading += OnMediaLoading;
            _core.PreviewBusyChanged += OnPreviewBusyChanged;
            _core.PreviewStrategyChanged += OnPreviewStrategyChanged;
            _core.PreviewCacheProgressChanged += OnPreviewCacheProgress;
            _core.SlicePoints.CollectionChanged += OnSlicePointsChanged;
            // 截点列表必须挂上数据源，否则「截点 +」加进去的点只更新了计数、列表永远空白。
            // 数据源不是原始截点串，而是「起止成对」打包后的行，这样一对截点占同一行。
            LstSlices.ItemsSource = _sliceRows;
            RebuildSliceRows();

            LblToolState.Text = _core.Ffmpeg.ToolsAvailable ? "ffmpeg 就绪" : "缺少 ffmpeg";
            LblToolState.Foreground = _core.Ffmpeg.ToolsAvailable
                ? (System.Windows.Media.Brush)FindResource("B.Green")
                : (System.Windows.Media.Brush)FindResource("B.Red");

            // 窗口置顶从配置页搬到标题栏：启动时按注册表恢复
            ApplyTopMost(AppSettings.GetBool("TOP_MOST"));

            // R112：窗口透明度同样按注册表恢复（标题栏拖拽条）。放在模式恢复之前，
            // 这样极简开场也是用户上次那份透明度，不会先全不透明再跳一下。
            InitWindowOpacity();

            // 极简模式同样启动恢复：勾着就直接以旧版尺寸开场（Width/Height 此时还没被
            // 用户动过，改了不会有重排闪烁），下次打开仍是那副小窗。
            if (AppSettings.GetBool("COMPACT_MODE"))
            {
                ApplyCompactMode(true, true);
            }
            else
            {
                // 普通模式：截点卡常驻在右侧预览列里（预览 → 媒体信息 → 截点，对齐 39 截图），
                // 不开独立列，窗口就是 1280 基准宽。
                ShowSliceColumnInPlace(false);
                Width = NormalWindowWidth;
            }

            // 预览放大也持久化：恢复时把取点按钮行收掉，预览框直接以放大态开场
            ApplyPreviewZoom(AppSettings.GetBool("PREVIEW_ZOOM"));


            if (!_core.Ffmpeg.ToolsAvailable)
            {
                _core.AppendLog("[警告] 未在程序目录找到 ffmpeg.exe / ffprobe.exe，媒体功能将不可用。");
            }

            Loaded += (s, e) =>
            {
                // --open 的文件要载进压缩页，所以先把它建出来；--page 再切走。
                Navigate("compress");
                if (!string.IsNullOrEmpty(_initialFile) && _compress != null)
                    _compress.SetInputFile(_initialFile);
                if (!string.IsNullOrEmpty(initialPage)) SelectNavByPage(initialPage);

                HookStartupWindowGuard();

                // R111：播放列表展开状态是持久的；恢复它只改列宽，不改窗口（守卫也不管这一列）。
                // 放大预览开着就先不收出来（放大要沉浸看图），退出放大时再按记忆恢复。
                if (AppSettings.GetBool("PLAYLIST_OPEN"))
                {
                    if (_previewZoom) _playlistHiddenByZoom = true;
                    else SetPlaylistOpen(true);
                }
            };

            // 一·2（R47）：R46 的「窗口自动贴合内容」（FitWindowToContent）已整段删除 ——
            // 用户明确要求「一律不改窗口尺寸」：窗口宽高只由启动常量、手动拖拽、预览区滚轮
            // 这三处决定；载入文件 / 切页 / 模式往返都不再动窗口。
            // 唯一例外 = 「图框适应」：载入横向视频时右侧预览列加宽，窗口同步**向右**加宽
            // （见 ApplyPreviewWidth），左侧内容不会被挤窄。
        }

        /// <summary>
        /// 本窗口在这个状态下应有的宽度（基准 + 图框适应加宽 + 极简下的截点独立列）。
        /// 与 <see cref="ApplyCompactMode"/> 里设宽度那段用的是同一套算法。
        /// </summary>
        private double ExpectedWindowWidth()
        {
            // R111：按「基准窗宽 − 基准预览列 + 实际预览列」算，而不是只加「图框适应」那 156 ——
            // 放大预览会把预览列算到 2/3 屏幕宽，旧算法（baseW + extra）不知道这段，
            // 启动守卫 tick 一到就把窗口宽度设回去 → 预览列纹丝不动、主内容列被压穿。
            double baseW = _compact ? CompactWindowWidth : NormalWindowWidth;
            double basePreview = _compact ? CompactPreviewWidth : NormalPreviewWidth;
            double preview = PreviewCol != null && PreviewCol.Width.Value > 1 ? PreviewCol.Width.Value : basePreview;
            double previewExtra = Math.Max(0, preview - basePreview);
            double slice = (SlicesCol != null && SlicesCol.Width.Value > 0) ? SlicesCol.Width.Value : 0;
            double list = (_playlistOpen && PlaylistCol != null) ? PlaylistCol.Width.Value : 0;
            return baseW + previewExtra + slice + list;
        }

        /// <summary>
        /// 启动尺寸守卫（R107）。
        /// <para>
        /// 🔴 现象：**有时**只是打开程序，窗口就被撑成 1300×759（基准 1144×759），
        /// 而 PreviewCol 仍是 264、没有视频 —— 不是「图框适应」，也不是本项目任何一处
        /// <c>Width =</c> 赋值（加了埋点复现时它就不出现了，典型的布局初始化时序问题）。
        /// 用户红线是「窗口尺寸不许自己变」，所以这里不等查清，先在首帧之后把它按住：
        /// ① 立刻把 MaxWidth/MaxHeight 锁到应有尺寸，挡住初始化期内的任何撑宽；
        /// ② 0.6 秒后解锁（之后用户照样能拖），并按当时的真实状态补一次应有的宽度
        ///    —— 这期间若已载入横向视频，「图框适应」的 +156 会在这里补上，不会被误吞。
        /// </para>
        /// </summary>
        private void HookStartupWindowGuard()
        {
            double expectH = _compact ? CompactWindowHeight : NormalWindowHeight;
            MaxWidth = ExpectedWindowWidth();
            MaxHeight = expectH;

            var guard = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
            guard.Tick += (s, e) =>
            {
                guard.Stop();
                MaxWidth = double.PositiveInfinity;
                // R114：用户在这 0.6s 内点了收起，上别的守卫解锁会把 38 的高度上限放掉，
                // 下一帧布局就把内容区重新算回来（窗口突然长高几百像素）。
                if (!_collapsed) MaxHeight = double.PositiveInfinity;

                if (IsWindowMaximized()) return;   // 用户已经最大化：别去动它

                double want = ExpectedWindowWidth();
                if (Math.Abs(Width - want) > 1) Width = want;
                if (!_collapsed && _compact && Math.Abs(Height - expectH) > 1) Height = expectH;
            };
            guard.Start();
        }

        // ════════════════ 窗口外壳 ════════════════

        /// <summary>
        /// 按页面名勾选左侧导航（R93 的 <c>--page</c> 启动参数用）。
        /// 勾选本身会触发 <see cref="OnNavChanged"/> 去 Navigate，不用另调。
        /// </summary>
        private void SelectNavByPage(string page)
        {
            RadioButton rb =
                string.Equals(page, "vmaf", StringComparison.OrdinalIgnoreCase) ? NavVmaf :
                string.Equals(page, "batch", StringComparison.OrdinalIgnoreCase) ? NavBatch :
                string.Equals(page, "queue", StringComparison.OrdinalIgnoreCase) ? NavQueue :
                string.Equals(page, "config", StringComparison.OrdinalIgnoreCase) ? NavConfig :
                string.Equals(page, "log", StringComparison.OrdinalIgnoreCase) ? NavLog :
                string.Equals(page, "command", StringComparison.OrdinalIgnoreCase) ? NavCommand :
                NavCompress;
            rb.IsChecked = true;
        }

        /// <summary>把置顶状态同时落到窗体与标题栏的开关上</summary>
        private void ApplyTopMost(bool on)
        {
            Topmost = on;
            if (BtnTopMost != null) BtnTopMost.IsChecked = on;
        }

        /// <summary>标题栏「置顶」开关：鼠标点击走 Click</summary>
        private void OnToggleTopMost(object sender, RoutedEventArgs e) { ApplyTopMostFromUi(); }

        /// <summary>标题栏「置顶」开关：键盘空格 / UIA TogglePattern 走 Checked / Unchecked</summary>
        private void OnTopMostStateChanged(object sender, RoutedEventArgs e) { ApplyTopMostFromUi(); }

        /// <summary>
        /// 以开关当前状态为准更新窗体与注册表。两条事件通道都汇到这里，做幂等处理，
        /// 鼠标点击时 Click + Checked 会各来一次，结果一致、不会互相打架。
        /// </summary>
        private void ApplyTopMostFromUi()
        {
            bool on = BtnTopMost.IsChecked == true;
            Topmost = on;
            AppSettings.Set("TOP_MOST", on);
        }

        // ════════════════ 极简模式 ════════════════
        //
        // 「像旧版那么小」= 旧版客户区 739×418（Form1.Designer.cs:1324 的 ClientSize）。
        // 新版是无边框窗口，Width/Height 本身就是客户区，所以直接对齐这两个数。
        //
        // 前提是页面的 UI 尺寸本身已按旧版重构（CompressView 全部用 25px 输入框 / 29px 按钮、
        // 预览列收窄，见 CompressView.xaml 顶部注释）。否则内容 DesiredSize 会把 Window 顶大，
        // 光设 Width/Height 是没用的。
        //
        // 极简模式在这基础上再做两件事：
        //   ① 左侧导航列 196→150、预览列 344→180，挤出横向空间；
        //   ② 窗口锁到 739×418。
        // 滚轮缩放（OnPreviewWheel）在极简模式下依旧可用。

        // 普通模式 = 原样（一切尺寸走全局样式 / XAML 里写的值），本文件不做任何覆盖。
        // 极简模式 = 在普通模式基础上「整体缩一档」，并且**必须完全可逆** ——
        //   关掉极简后所有被改过的属性都要还原成上面这些常量。

        /// <summary>普通模式布局基准（= XAML 里写的原始值，改这里要同步 XAML）</summary>
        // R111：导航列 196 → 164（用户：「左边目录栏太宽 浪费空间」）。
        // 省下的 32px 归主内容列，窗口宽度不动。
        private const double NormalNavWidth = 140;
        private const double NormalMainMinWidth = 420;
        private const double NormalPreviewWidth = 264;
        private const double NormalPreviewMinWidth = 220;
        private const double NormalPreviewWideWidth = 420;
        // 普通模式基准宽度：**不含**截点列（截点列由 ShowSliceColumnExtra 额外加宽，
        // 保证「已有控件不动」）。
        // 一·3（R47）：1280 → 1144 —— 取「预览区滚轮下滚 3 格」的档位（用户实测该尺寸
        // 「正正好」：主页「剪辑」按钮行下方不再有多余留白，且再小 1 格就会出现滚动条）。
        // 预览列同步 300 → 264（滚轮那 3 格每格 12px，正好也是 -36）。
        private const double NormalWindowWidth = 1144;
        // 一·3（R47）：795 → 759（同上，滚轮 3 格 × 12）。低于 ~735 纵向 + 横向滚动条同时出现。
        private const double NormalWindowHeight = 759;
        private const double NormalLstSlicesHeight = 128;
        private const double NormalPreviewRowMin = 150;

        // 截点独立列宽度（面板内容宽）：普通 300 / 极简 292（靠它在标题行放下导入/导出/清空三个按钮）
        private const double SlicesPaneWidth = 300;
        private const double SlicesPaneCompactWidth = 292;

        /// <summary>极简模式布局基准（宽度 R46 二·2 按「刚好容纳三列坐标 320 , 240」收紧）</summary>
        // 极简模式基准宽度：
        //   左侧图标栏 44 + 分隔 1 + 内容列 367 + 分隔 1 + 预览列 236 + 左右各 1 边框 → 651。
        //   卡片不再定宽（R45 的 392 定宽已删）：R46 二·2 起极简下滚动区「横向禁用」→ 内容
        //   按视口宽度填充 → 卡片宽度恒等于视口（零留白、载入文件前后零变化），窗口拉大
        //   卡片跟着变宽。
        private const double CompactNavIconWidth = 44;
        private const double CompactNavTextWidth = 132;
        // 内容列 367 = 卡片内容 338 + 卡片内边距/边框 16 + PageHost 边距 7 + 滚动区右衬 6。
        //   338 = 裁剪行「起点 / 终点 / 宽高」三字段各 77.2 —— 恰好显示下 "320 , 240"
        //   （文本 63.3 + 内边距 8 + 边框 2 = 73.3，余量 3.9）；窗口再窄终点框就会截字。
        //   注：4 位坐标（如 "1920 , 1080"，文本 77.3）需要窗口 ≈684 才完整，用户拉宽即可。
        private const double CompactMainMinWidth = 367;
        private const double CompactPreviewWidth = 236;
        private const double CompactPreviewMinWidth = 190;
        // 极简下预览列不放宽（37 截图里预览就是 236 宽，横向视频也只等比缩在框内）。
        private const double CompactPreviewWideWidth = 236;
        // 极简窗口宽 651 = 1(边框)+44(导航)+1(分隔)+367(内容列)+1(分隔)+236(预览)+1(边框)。
        private const double CompactWindowWidth = 651;
        private const double CompactWindowHeight = 418;
        private const double CompactLstSlicesHeight = 62;
        private const double CompactPreviewRowMin = 60;

        private bool _compact;
        private bool _navExpanded;   // 极简模式下是否临时展开导航文字
        private bool _previewZoom;   // 预览放大：隐藏取点按钮，让预览图填满整框（两种模式通用）
        private bool _playlistOpen;  // R111：右侧「同级目录视频」播放列表是否展开（只改列宽，不改窗口）
        // ApplyCompactMode 已把「图框适应」的加宽计入窗口宽，避免 ApplyNavMode→ApplyPreviewWidth 再补一次。
        private bool _skipPreviewWidthDelta;

        // ── R114 标题栏收起 / 展开 ───────────────────────────────────
        // 收起态的窗口高 = 36 标题栏 + 上下各 1px 边框。参考 sortFileN 第三十五轮：
        // 只放开下限没用（布局会在事件循环里把隐藏的内容区算回来），必须 min/max 一起锁死。
        private const double CollapsedWindowHeight = 38;
        private bool _collapsed;
        private double _expandedHeight;      // 收起前的窗口高（不落盘：启动永远展开）
        private double _expandedMinHeight;   // 收起前的 MinHeight（普通 640 / 极简 300）

        // ── R112 标题栏透明度拖拽条 ──────────────────────────────────
        // 下限 30%：再淡下去标题栏/正文都认不出来，窗口等于消失。
        private const int OpacityMinPct = 30;
        private const double OpacitySliderWide = 88;    // 普通模式宽度
        private const double OpacitySliderNarrow = 60;  // 极简模式宽度（标题栏要留给窗口按钮）
        // 滑块初始化期间（XAML 设值 + 启动恢复）也会触发 ValueChanged，这时只应用、不回写注册表，
        // 否则 XAML 里那个 Value="100" 会先把用户存的透明度冲掉。
        private bool _opacityReady;
        private int _opacityPct = 100;

        // ── R113 只让「底板」变透，字体 / 控件 / 预览图保持完全不透明 ──
        // 实现方式：窗口 AllowsTransparency=True（逐像素 alpha），把调色板里**背景类**画刷的
        // Color.A 按百分比缩放。文字色、语义强调色、预览位图一律不碰 —— 它们本来就 alpha=255，
        // 这正是「拉滑块时字不变淡」的全部秘密。
        //   旧做法（R112）是给 HWND 挂 WS_EX_LAYERED + LWA_ALPHA，那是**整窗统一 alpha**，
        //   字、按钮、视频帧全都一起变淡，用户要的显然不是那个。
        private static readonly string[] OpacityBgBrushKeys =
        {
            "B.Surface", "B.SurfaceHover", "B.SurfaceActive", "B.SurfaceSunken", "B.Panel",
            "B.Border", "B.BorderSoft", "B.BorderStrong",
            "B.AccentSoft", "B.Scrim",
        };
        private static readonly string[] OpacityBgGradientKeys = { "B.WindowGradient" };

        private readonly Dictionary<string, Color> _opacityBaseColors = new();
        private readonly Dictionary<string, Color[]> _opacityBaseStops = new();
        private bool _opacityBaseReady;

        /// <summary>
        /// 启动时按注册表恢复窗口透明度，并把拖拽条摆到对应位置。
        /// 与 TOP_MOST / COMPACT_MODE / PREVIEW_ZOOM / PLAYLIST_OPEN 同一套做法：状态持久化在
        /// <c>HKCU\ffmSettings</c> 的 <c>WINDOW_OPACITY</c>（整数百分比 30~100）。
        /// </summary>
        private void InitWindowOpacity()
        {
            int pct = AppSettings.GetInt("WINDOW_OPACITY", 100);
            if (pct < OpacityMinPct) pct = OpacityMinPct;
            if (pct > 100) pct = 100;

            if (SldOpacity != null) SldOpacity.Value = pct;   // 触发 OnOpacityChanged（此时 _opacityReady=false，不回写）
            ApplyWindowOpacity(pct);
            _opacityReady = true;
        }

        /// <summary>
        /// 把百分比落到窗体上。标题栏拖拽条的**唯一出口**。<para>
        /// 只改「背景类」画刷的 alpha，字体 / 控件 / 预览图一点不动 —— 详见
        /// <see cref="ApplyOpacityToBrushes"/>。窗口本身是 <c>AllowsTransparency=True</c>，
        /// 底板透了才能看见后面的桌面 / 别的程序；这不是给整窗套一层黑纱。
        /// </para>
        /// </summary>
        private void ApplyWindowOpacity(int pct)
        {
            if (pct < OpacityMinPct) pct = OpacityMinPct;
            else if (pct > 100) pct = 100;
            _opacityPct = pct;

            ApplyOpacityToBrushes(pct);

            if (SldOpacity != null)
            {
                SldOpacity.ToolTip = pct >= 100
                    ? "窗口透明度 100%（向左拖动变淡，文字与画面始终保持清晰）"
                    : string.Format("窗口透明度 {0}%（向右拖动恢复）", pct);
            }
        }

        /// <summary>
        /// 把调色板里「背景类」画刷（底板 / 卡片 / 输入框 / 分隔线 / 遮罩 / 窗口渐变）
        /// 的 alpha 按 <paramref name="pct"/> 缩放；100% 时精确还原成原始色值。<para>
        /// 这些画刷在 <c>Themes/Palette.xaml</c> 里是**共享实例**，改一个 Color 立刻反映到
        /// 所有引用处（含五个页面 View），所以不用逐个控件找。<para>
        /// 文字色 <c>B.Text*</c>、语义色 <c>B.Accent / B.Green / B.Red …</c>、Logo 渐变、
        /// 预览位图**都不在名单里**：它们必须保持不透明，否则等于又退回整窗变淡。
        /// </para>
        /// </summary>
        /// <summary>
        /// 把「背景类」画刷的 alpha 按 <paramref name="pct"/> 缩放。<para>
        /// 🔴 做法是**每次换一个全新画刷实例**塞进 <c>Window.Resources</c>，而不是原地改 Color：
        /// 画刷只要进过 ResourceDictionary 就会被 Seal/Freeze（连 <c>po:Freeze="False"</c> 都挡不住
        /// ResourceDictionary 的 Seal），冻结后写 Color 直接抛「处于只读状态」，表现就是
        /// 用户报的「一些面板控件没有透明化」。<para>
        /// 配套改动：所有背景引用都从 <c>StaticResource</c> 换成了 <c>DynamicResource</c>
        /// （StaticResource 解析一次就焊死在旧实例上，换 key 也没用）。
        /// **以后新增背景色请继续用 DynamicResource + 登记进上面的 key 清单。**
        /// </para>
        /// </summary>
        private void ApplyOpacityToBrushes(int pct)
        {
            CaptureOpacityBase();
            if (_opacityBaseColors.Count == 0 && _opacityBaseStops.Count == 0) return;

            double k = Math.Clamp(pct, OpacityMinPct, 100) / 100.0;

            foreach (var kv in _opacityBaseColors)
            {
                Color c = kv.Value;
                Resources[kv.Key] = new SolidColorBrush(
                    Color.FromArgb(ScaleAlpha(c.A, k), c.R, c.G, c.B));
            }

            foreach (var kv in _opacityBaseStops)
            {
                Color[] src = kv.Value;
                var g = new LinearGradientBrush();
                for (int i = 0; i < src.Length; i++)
                {
                    Color c = src[i];
                    double offset = src.Length <= 1 ? 0 : (double)i / (src.Length - 1);
                    g.GradientStops.Add(new GradientStop(
                        Color.FromArgb(ScaleAlpha(c.A, k), c.R, c.G, c.B), offset));
                }
                Resources[kv.Key] = g;
            }
        }

        /// <summary>
        /// 第一次应用时把画刷**原始**颜色抄下来，之后每次都从原始值重算
        /// （否则反复乘会越拖越淡，滑回 100% 也回不到原色）。<para>
        /// 注意采集必须发生在任何替换之前，所以这里读的是资源字典里的原实例；
        /// 100% 时缩放系数为 1，颜色与原值逐位相同。
        /// </para>
        /// </summary>
        private void CaptureOpacityBase()
        {
            if (_opacityBaseReady) return;
            var app = Application.Current;
            if (app == null) return;
            _opacityBaseReady = true;

            foreach (string key in OpacityBgBrushKeys)
            {
                if (app.TryFindResource(key) is SolidColorBrush b) _opacityBaseColors[key] = b.Color;
            }
            foreach (string key in OpacityBgGradientKeys)
            {
                if (app.TryFindResource(key) is GradientBrush g)
                    _opacityBaseStops[key] = g.GradientStops.Select(s => s.Color).ToArray();
            }
        }

        private static byte ScaleAlpha(byte a, double k)
        {
            if (k >= 1.0) return a;
            // Math.Round 默认银行家舍入，alpha 用 AwayFromZero（45% × 255 = 114.75 → 115）
            return (byte)Math.Round(a * k, MidpointRounding.AwayFromZero);
        }

        private void OnOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            // Math.Round 默认是银行家舍入（x.5 抹到偶数），滑块停在 87.5 这种位置会给出 88/88 之外的
            // 意外值，这里明确按四舍五入取整。
            int pct = (int)Math.Round(e.NewValue, MidpointRounding.AwayFromZero);
            ApplyWindowOpacity(pct);
            if (_opacityReady) AppSettings.Set("WINDOW_OPACITY", pct);
        }

        /// <summary>
        /// 导航栏形态切换。
        /// 普通模式：永远 196 宽、NavButton（图标 + 文字）。
        /// 极简模式：默认 44 宽、NavButtonIcon（只有图标，文字进 ToolTip）；点展开按钮则 132 宽 + 文字。
        /// </summary>
        private void ApplyNavMode()
        {
            bool iconOnly = _compact && !_navExpanded;

            NavCol.Width = new GridLength(iconOnly
                ? CompactNavIconWidth
                : (_compact ? CompactNavTextWidth : NormalNavWidth));
            NavStack.Margin = _compact ? new Thickness(4, 4, 4, 4) : new Thickness(8, 8, 8, 8);

            MainCol.MinWidth = _compact ? CompactMainMinWidth : NormalMainMinWidth;
            PreviewCol.MinWidth = _compact ? CompactPreviewMinWidth : NormalPreviewMinWidth;
            ApplyPreviewWidth();          // 预览列实际宽度（受「图框适应」影响）

            object style = FindResource(iconOnly ? "NavButtonIcon" : "NavButton");
            foreach (RadioButton rb in NavButtons())
                rb.Style = (Style)style;

            // 展开按钮只在极简模式出现
            BtnNavExpand.Visibility = _compact ? Visibility.Visible : Visibility.Collapsed;
            BtnNavExpand.Style = (Style)FindResource(_compact ? "Btn.Tight" : "Btn.Ghost");
            BtnNavExpand.Content = iconOnly ? "»" : "«";
        }

        private IEnumerable<RadioButton> NavButtons()
        {
            yield return NavCompress;
            yield return NavBatch;
            yield return NavQueue;
            yield return NavConfig;
            yield return NavLog;
            yield return NavCommand;
        }

        private void OnToggleNavExpand(object sender, RoutedEventArgs e)
        {
            _navExpanded = !_navExpanded;
            ApplyNavMode();
        }

        /// <summary>预览放大开关：鼠标点击走 Click</summary>
        private void OnTogglePreviewZoom(object sender, RoutedEventArgs e) { ApplyPreviewZoomFromUi(); }

        /// <summary>预览放大开关：键盘空格 / UIA TogglePattern 走 Checked / Unchecked</summary>
        private void OnPreviewZoomStateChanged(object sender, RoutedEventArgs e) { ApplyPreviewZoomFromUi(); }

        /// <summary>
        /// 「预览放大」：把取点按钮行收掉，预览框就填满原本被那一行占的位置；按钮再点一次还原。
        /// 状态持久化到注册表 PREVIEW_ZOOM。
        /// </summary>
        private void ApplyPreviewZoomFromUi()
        {
            bool on = BtnPreviewZoom.IsChecked == true;
            ApplyPreviewZoom(on);
            AppSettings.Set("PREVIEW_ZOOM", on);
        }

        /// <summary>套用预览放大。两种模式通用，且与极简模式互不干扰。</summary>
        private void ApplyPreviewZoom(bool on)
        {
            // R111：放大预览 = 沉浸看图。播放列表先收起来并把它那 200 宽还给窗口 ——
            // 否则「2/3 屏宽」里挤掉 200 之后，预览列连 420 都保不住，放大了等于没放大。
            // 退出放大时按原样恢复（用户自己关掉的列表不会被凭空打开：只有 _playlistHiddenByZoom 才算）。
            if (on && _playlistOpen)
            {
                _playlistHiddenByZoom = true;
                _playlistOpen = false;
                if (PlaylistPane != null) PlaylistPane.Visibility = Visibility.Collapsed;
                if (PlaylistCol != null) PlaylistCol.Width = new GridLength(0);
                if (BtnPlaylist != null && BtnPlaylist.IsChecked == true)
                {
                    _suppressPlaylistToggle = true;
                    BtnPlaylist.IsChecked = false;
                    _suppressPlaylistToggle = false;
                }
            }
            else if (!on && _playlistHiddenByZoom)
            {
                _playlistHiddenByZoom = false;
                SetPlaylistOpen(true);
            }

            _previewZoom = on;
            if (BtnPreviewZoom != null) BtnPreviewZoom.IsChecked = on;

            // 三·1（通用）：放大预览 = 清空预览框内**除了预览图以外的一切** ——
            //   取点按钮行、「预览」标题文字、时间戳、「载入文件后显示预览」占位提示全部收起，
            //   只留画面本体。
            //   ⚠️ 放大按钮（BtnPreviewZoom）本身在标题行 RowCapPreview 里，行和按钮都必须保留，
            //      否则点一次就再也点不回来（旧 bug：「放大按钮只能点击一次」）。
            if (RowPickMode != null)
                RowPickMode.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            if (CapPreview != null)
                CapPreview.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            if (LblPreviewTime != null)
                LblPreviewTime.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            if (LblNoPreview != null)
                LblNoPreview.Visibility = on ? Visibility.Collapsed : Visibility.Visible;

            // 一·2（仅普通模式）：放大时把右侧预览列里的「媒体信息 / 截点」两张卡也一并收起，
            //   整列只剩预览卡（`*` 行自动吃满全列高）。
            //   极简模式不碰这两张卡 —— 它们本来就被 ApplyCompactMode 收起 / 搬进独立列，
            //   显隐完全由模式切换管理，这里插手会在切回普通时把状态搅乱。
            if (!_compact)
            {
                if (CardMedia != null)
                    CardMedia.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
                if (SlicesInlineHost != null)
                    SlicesInlineHost.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            }

            // 放大时把预览卡片与舞台的内边距也收小，让画面真正「填满框」。
            // ⚠️ 顶部 21px 必须保留 —— 那是「预览」骑线标题行的位置，标题行本身带 -32 负边距
            //    （探出卡片上边框约 9px），一旦顶部内边距被压到 4，整行（含放大按钮）会跑到
            //    卡片外被 layout clip 裁掉，表现就是「放大按钮点一次之后再也点不到」。
            //    探出部分被裁的完整机理见 MainWindow.xaml 里 RowCapPreview / StageCanvas 的注释。
            if (StageHost != null)
                StageHost.Padding = new Thickness(0);
            ApplyPreviewCardPadding();
            LayoutStage();

            // R111：放大后两张卡收起 → 预览框变高 → 「图框适应」要按新高度重算宽度。
            // 第一次用的是收起前的旧高度（够用即可），再等一帧按真实高度收敛一次。
            // 🔴 宽度这里**硬设一次**（不用增量加减）：放大 / 退出、列表收起 / 恢复、开关被
            //    Click + Checked 双触发 …… 各条路径都做过 ±delta 的话会累加成 1700 这种怪宽度。
            _skipPreviewWidthDelta = true;      // 让 ApplyPreviewWidth 只调列宽、不补窗口
            ApplyPreviewWidth();
            if (!IsWindowMaximized()) Width = ExpectedWindowWidth();
            if (on)
            {
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (_previewZoom) ApplyPreviewWidth();
                }), DispatcherPriority.Loaded);
            }
        }

        /// <summary>
        /// 预览卡片内边距的唯一出口：同时受「极简模式」与「预览放大」影响，
        /// 且无论哪种组合都必须保住顶部 21px（骑线标题行的位置）。
        /// </summary>
        private void ApplyPreviewCardPadding()
        {
            if (CardPreview == null) return;

            double lr = _previewZoom ? 4 : (_compact ? 8 : 14);
            double bottom = _previewZoom ? 4 : (_compact ? 6 : 12);
            CardPreview.Padding = new Thickness(lr, 21, lr, bottom);
        }

        /// <summary>标题栏「极简模式」开关：鼠标点击走 Click</summary>
        private void OnToggleCompact(object sender, RoutedEventArgs e) { ApplyCompactFromUi(); }

        /// <summary>标题栏「极简模式」开关：键盘空格 / UIA TogglePattern 走 Checked / Unchecked</summary>
        private void OnCompactStateChanged(object sender, RoutedEventArgs e) { ApplyCompactFromUi(); }

        /// <summary>
        /// 压缩页点了「截点 +」并成功加入一个截点。
        /// 截点列表**单独开到右侧一列**（旧版 button18_Click 同款行为：显示 listBox3 并把
        /// 窗口向右加宽 100px，让列表不挤在预览区里）。
        /// 普通模式本来就常驻，所以这里只在极简模式下才需要「展开」。
        /// </summary>
        private void OnSlicePointAdded()
        {
            if (!_compact) return;      // 普通模式截点卡一直显示
            ShowSliceColumn(true);
        }

        /// <summary>
        /// 截点列（**只服务极简模式**）。
        /// 普通模式：`CardSlices` 就常驻在右侧预览列里（预览 → 媒体信息 → 截点，对齐 39 截图）；
        /// 极简模式：截点为空时整列收起，点了「截点 +」才把 `CardSlices` 搬到最右独立列，
        ///           并把窗口同步加宽（旧版 button18_Click 同款：窗口右扩 100px 显示 listBox3）。
        ///
        /// 二·6：独立列**必须占自己的固定宽度**（SlicesCol 定宽 + 分隔线 1px），
        /// 这样「已有控件（压缩页 / 预览框）一点不动」，内容只是整体向右延展出去。
        /// </summary>
        private void ShowSliceColumn(bool show)
        {
            if (SlicesPane == null) return;
            bool already = SlicesPane.Visibility == Visibility.Visible;
            ShowSliceColumnInPlace(show);

            if (already == show) return;
            if (IsWindowMaximized()) return;

            // 列宽 = 面板宽 + 分隔线 + 面板左右外边距（8 + 14）
            double col = (_compact ? SlicesPaneCompactWidth : SlicesPaneWidth) + 1 + 22;
            // 显示：整体向右延展（窗口加宽）；隐藏：把多出来的宽度收回去。
            Width = Math.Max(MinWidth, show ? Width + col : Width - col);
        }

        /// <summary>
        /// 只改显隐与列宽，**不动窗口尺寸**；并把 `CardSlices` 在
        /// 「右侧预览列内联位」与「最右独立列」之间搬运。
        /// </summary>
        private void ShowSliceColumnInPlace(bool show)
        {
            if (SlicesPane == null) return;

            MoveSlicesCardToOwnColumn(show);

            SlicesPane.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (SlicesSep != null)
                SlicesSep.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            double col = (_compact ? SlicesPaneCompactWidth : SlicesPaneWidth) + 1 + 22;
            SlicesCol.Width = show ? new GridLength(col) : new GridLength(0);
        }

        /// <summary>
        /// 把截点卡搬到独立列（<c>true</c>）或搬回右侧预览列（<c>false</c>）。
        /// 摘挂之前必须先从原父容器移除，否则 WPF 会抛「元素已有父级」。
        /// </summary>
        private void MoveSlicesCardToOwnColumn(bool own)
        {
            if (CardSlices == null || SlicesPane == null || SlicesInlineHost == null) return;

            var target = own ? SlicesPane : (Panel)SlicesInlineHost;
            if (ReferenceEquals(CardSlices.Parent, target)) return;

            var parent = CardSlices.Parent as Panel;
            if (parent != null) parent.Children.Remove(CardSlices);
            target.Children.Add(CardSlices);
        }

        /// <summary>极简模式下截点为空时把截点卡整个收起（普通模式常驻，不动）</summary>
        private void HideSlicesColumnIfEmpty()
        {
            if (!_compact) return;
            if (_core.SlicePoints.Count == 0)
            {
                SlicesInlineHost.Visibility = Visibility.Collapsed;
                ShowSliceColumn(false);
            }
        }

        private bool IsWindowMaximized()
        {
            return WindowState == WindowState.Maximized;
        }

        /// <summary>压缩页清空（或换文件后清空）截点：极简下把整列收起来</summary>
        private void OnSlicePointsCleared()
        {
            HideSlicesColumnIfEmpty();
        }

        /// <summary>
        /// 以开关当前状态为准套用极简 / 普通布局，并把状态写进注册表（COMPACT_MODE）。
        /// 两条事件通道（Click、Checked/Unchecked）都汇到这里，重复调用结果一致。
        /// </summary>
        private void ApplyCompactFromUi()
        {
            bool on = BtnCompact.IsChecked == true;
            ApplyCompactMode(on, true);
            AppSettings.Set("COMPACT_MODE", on);
        }

        /// <summary>
        /// 套用布局。<paramref name="resizeWindow"/> 为 true 时同时把窗体尺寸挪到该模式的
        /// 基准值（用户手动切换时用）。
        ///
        /// 极简模式的取向：**尽可能压缩、绝不出滚动条**。
        /// 左侧导航收成「只有图标」（可点展开按钮放出文字），预览列与页面外边距收到最小。
        /// 关掉极简必须完全还原成普通模式的值。
        /// </summary>
        private void ApplyCompactMode(bool on, bool resizeWindow)
        {
            _compact = on;

            if (BtnCompact != null) BtnCompact.IsChecked = on;

            if (on) _navExpanded = false;      // 进极简默认收起导航文字
            ApplyNavMode();

            // ① 内容区 / 预览列外边距
            PageHost.Margin = on ? new Thickness(4, 4, 3, 3) : new Thickness(14, 10, 8, 8);
            PreviewPane.Margin = on ? new Thickness(3, 4, 4, 3) : new Thickness(8, 10, 14, 8);
            PreviewRowTop.MinHeight = on ? CompactPreviewRowMin : NormalPreviewRowMin;

            // ①′ 标题栏透明度拖拽条（R112）：极简窗口只有 651 宽，滑块按窄档收一收，
            //     否则标题栏左右两侧（标题 + 编码徽标 / 五个窗口按钮）会顶到一起把滑块挤没。
            if (SldOpacity != null)
                SldOpacity.Width = on ? OpacitySliderNarrow : OpacitySliderWide;

            // ② 右侧卡片的内边距与间距
            //    CardPreview 的「预览」标题是骑线标题，顶部必须留够 21px（样式 Card.Group 的值），
            //    极简下只压左右与底部，顶部保持不动，否则标题会被顶出卡片裁掉。
            ApplyPreviewCardPadding();
            CardPreview.Margin = on ? new Thickness(0, 0, 0, 6) : new Thickness(0, 0, 0, 10);
            CardSlices.Margin = new Thickness(0, 0, 0, 0);

            // 二·6：极简下截点卡与 CompressView 的卡片同一档 —— 内边距 (7,2)、标题行负边距 -4
            //    （标题顶在边框线上、不再骑线出卡）。截点独立列环境下超出卡片上边框的部分
            //    不渲染，之前骑线 -30 时标题上半截正好被裁掉约四分之一。
            CardSlices.Padding = on ? new Thickness(7, 2, 7, 2) : new Thickness(14, 21, 14, 12);
            RowSliceTitle.Margin = on ? new Thickness(0, -4, 0, 3) : new Thickness(0, -30, 0, 6);
            LblSliceTitle.FontSize = on ? 11 : 12.5;

            // ④ 截点列表高度与提示（独立列里拉伸填满整列；内联在右侧列时用 Min/Max 夹住高度，
            //    否则 Auto 行会被列表撑到无限高）
            LstSlices.MinHeight = on ? CompactLstSlicesHeight : NormalLstSlicesHeight;
            LstSlices.MaxHeight = on ? double.PositiveInfinity : NormalLstSlicesHeight;
            //    R49：列表外面套了一层拖拽宿主（Grid），上下间距挪到宿主上；列表本身清零，
            //    否则宿主 + 列表各吃一份边距，模式往返后会多出 6/8 的间隙（不可逆的坑）。
            SliceListHost.Margin = on ? new Thickness(0, 4, 0, 6) : new Thickness(0, 6, 0, 8);
            LstSlices.Margin = new Thickness(0);
            LblSliceTitle.Text = on ? "截点" : "截点（每行一段）";

            // ④″ 「预览」标题：极简下与其它骑线标题同一档（二·6：之前漏改，显得偏大）
            CapPreview.FontSize = on ? 11 : 12.5;

            // ④‴ 截点卡里的按钮（导入 / 导出 / 清空 / 切片并合并 / 单独切片）：
            //      极简下统一收到与其它按钮同一档（三·1：之前偏大）
            BtnImportSlices.Padding = on ? new Thickness(5, 0, 5, 0) : new Thickness(7, 2, 7, 2);
            BtnExportSlices.Padding = on ? new Thickness(5, 0, 5, 0) : new Thickness(7, 2, 7, 2);
            foreach (var b in new[] { BtnMergeSlices, BtnSplitSlices })
            {
                // 一·1（R47）：普通档再矮一档 —— 30 → 26（含 MinHeight，BtnBase 的 MinHeight=30
                //       会把显式 Height 顶回去），上下内边距 7 → 3，否则 12.5px 文字被裁。
                //       整组水平居中由 XAML 的 Grid HorizontalAlignment=Center 负责。
                //       极简档维持 R44 的 24。
                b.Height = on ? 24 : 26;
                b.MinHeight = on ? 0 : 26;
                b.FontSize = on ? 11.5 : (double)FindResource("FontSizeNormal");
                b.Padding = on ? new Thickness(8, 0, 8, 0) : new Thickness(14, 3, 14, 3);
            }

            // ④′ 截点卡位置与显隐（一·1 / 三·2）：
            //    普通模式 = 常驻在右侧预览列里（预览 → 媒体信息 → 截点，对齐 39 截图），**不开独立列**；
            //    极简模式 = 有截点才搬到最右独立列显示（旧版 listBox3 默认隐藏，button18_Click 才弹出）。
            //    媒体信息卡只在普通模式显示（极简窗口装不下，信息仍在底部状态栏）。
            //    一·2：普通模式下若预览放大开着，这两张卡维持收起（与 ApplyPreviewZoom 同一套判定，
            //    避免模式切换把放大状态顶掉）。
            bool rightCards = !on && !_previewZoom;
            CardMedia.Visibility = rightCards ? Visibility.Visible : Visibility.Collapsed;
            MediaRow.Height = rightCards ? GridLength.Auto : new GridLength(0);
            SlicesPane.Width = on ? SlicesPaneCompactWidth : SlicesPaneWidth;
            bool slicesOwnColumn = on && _core.SlicePoints.Count > 0;
            // 二·5：极简下内联位**永远不显示** —— 无截点时整卡隐藏（旧版 listBox3 默认隐藏），
            // 有截点时卡搬到最右独立列（ShowSliceColumnInPlace）；普通模式常驻右侧预览列。
            SlicesInlineHost.Visibility = rightCards ? Visibility.Visible : Visibility.Collapsed;
            ShowSliceColumnInPlace(slicesOwnColumn);

            // ⑤ 各页内部（R47 二·1：配置管理 / 执行日志 / 自定义命令三页也补上紧凑档）
            if (_compress != null) _compress.ApplyCompactMode(on);
            if (_batch != null) _batch.ApplyCompactMode(on);
            if (_queue != null) _queue.ApplyCompactMode(on);
            if (_vmafView != null) _vmafView.ApplyCompactMode(on);
            if (_config != null) _config.ApplyCompactMode(on);
            if (_log != null) _log.ApplyCompactMode(on);
            if (_command != null) _command.ApplyCompactMode(on);

            // ⑥ 窗口尺寸与可缩小下限
            //    基准宽度只算「导航 + 内容 + 预览」；极简下若截点独立列显示，再把列宽另外加上去，
            //    这样独立列永远是向右延展、不挤压已有控件。
            double sliceCol = slicesOwnColumn
                ? SlicesPaneCompactWidth + 1 + 22
                : 0;
            // R111：播放列表展开时，它的宽度同样「向右延展」，不从主内容列里抢。
            // R114：收起态 WorkGrid 不可见（ActualWidth=0），ApplyPlaylistWidth 会把它误算到
            // 下限 120；此时按该模式的标准宽硬设，别读折叠中的布局。
            double listCol = 0;
            if (_playlistOpen && PlaylistCol != null)
            {
                if (_collapsed)
                    PlaylistCol.Width = new GridLength(on ? PlaylistCompactWidth : PlaylistPreferredWidth);
                else
                    ApplyPlaylistWidth();
                listCol = PlaylistCol.Width.Value;
            }
            // R114：收起态下标题栏的极简开关仍然可用，但不能让模式切换把 38 的锁拆掉。
            // 只更新「展开后该回到哪个高度」，等用户点 ⌄ 时再用这个高度还原。
            if (_collapsed)
            {
                _expandedHeight = on ? CompactWindowHeight : NormalWindowHeight;
                _expandedMinHeight = on ? 300 : 640;
            }

            if (on)
            {
                // 二·2（R46）：下限 = 窗口基准宽 651 —— 内容列恰好容纳裁剪行三个坐标字段
                // （各 77.2，「320 , 240」完整、余量 3.9）；再窄终点框就会截字。
                // 卡片是填充语义（CompressView 横向 Disabled），窗口拉大卡片跟着变宽、零留白。
                MinWidth = CompactWindowWidth;
                if (!_collapsed) MinHeight = 300;
                MainCol.MinWidth = CompactMainMinWidth;
                if (resizeWindow)
                {
                    // 这里已把「图框适应」的加宽（CompactPreviewExtra）算进窗口宽，
                    // 紧跟着 ApplyPreviewWidth 不得再补一次（否则窗口白鼓 56px）。
                    _skipPreviewWidthDelta = true;
                    Width = CompactWindowWidth + sliceCol + CompactPreviewExtra() + listCol;
                    if (!_collapsed) Height = CompactWindowHeight;
                }
            }
            else
            {
                MinWidth = 1060;
                if (!_collapsed) MinHeight = 640;
                MainCol.MinWidth = NormalMainMinWidth;
                if (resizeWindow)
                {
                    // 一·2（R47）：只还原基准几何，不再自动贴合内容（FitWindowToContent 已删）。
                    //   但「图框适应」这条例外必须保留：载入横向视频时预览列被加宽了多少，
                    //   窗口就补多少（往右加宽、左边缘不动）。否则回到普通档时窗口仍按
                    //   264 的窄基准走，主内容列会被加宽的预览列挤窄、挤出横向滚动条。
                    Width = NormalWindowWidth + NormalPreviewExtra() + listCol;
                    if (!_collapsed) Height = NormalWindowHeight;
                }
            }
        }

        /// <summary>
        /// 极简模式下，预览列因「图框适应」被加宽时，窗口需要同步补上的那一段宽度 ——
        /// 否则加宽预览会从主内容列里挤走宽度，把「剪辑 … 截点 +」那一行挤断。
        /// </summary>
        private double CompactPreviewExtra()
        {
            bool widen = _core.FrameFitWindow && _core.VideoWidth > _core.VideoHeight && _core.VideoWidth > 0;
            return widen ? (CompactPreviewWideWidth - CompactPreviewWidth) : 0;
        }

        /// <summary>
        /// 普通模式下同一件事：预览列因「图框适应」被加宽时，窗口要同步补上的那一段宽度。
        /// 与 <see cref="CompactPreviewExtra"/> 同源，只是基准换成普通档（264 → 420）。
        /// </summary>
        private double NormalPreviewExtra()
        {
            bool widen = _core.FrameFitWindow && _core.VideoWidth > _core.VideoHeight && _core.VideoWidth > 0;
            return widen ? (NormalPreviewWideWidth - NormalPreviewWidth) : 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        [StructLayout(LayoutKind.Sequential, Pack = 0)]
        private struct RECT { public int left, top, right, bottom; }

        [StructLayout(LayoutKind.Sequential)]
        private struct MONITORINFO
        {
            public int cbSize;
            public RECT rcMonitor;
            public RECT rcWork;
            public uint dwFlags;
        }

        [DllImport("user32.dll")]
        private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

        [DllImport("user32.dll")]
        private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);


        private const int WM_GETMINMAXINFO = 0x0024;
        private const uint MONITOR_DEFAULTTONEAREST = 2;

        // ── R113 说明：窗口透明度不再走 HWND 分层 ──
        // R112 用 SetLayeredWindowAttributes 做整窗 alpha，字和预览图会跟着一起变淡；
        // 现在改成 AllowsTransparency + 调色板背景画刷 alpha，所以那些 P/Invoke 全部删掉了。
        // 千万别再往 WndProc 里加「强制 WS_EX_LAYERED」那种守卫：分层窗口由 WPF 自己管，
        // 外面插手会和 UpdateLayeredWindow 打架。

        private void OnSourceInitialized(object sender, EventArgs e)
        {
            var source = (HwndSource)PresentationSource.FromVisual(this);
            source?.AddHook(WndProc);
        }

        /// <summary>修正无边框窗口最大化时盖住任务栏的问题</summary>
        private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_GETMINMAXINFO)
            {
                var mmi = (MINMAXINFO)Marshal.PtrToStructure(lParam, typeof(MINMAXINFO));
                IntPtr monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);

                if (monitor != IntPtr.Zero)
                {
                    var info = new MONITORINFO { cbSize = Marshal.SizeOf(typeof(MONITORINFO)) };
                    if (GetMonitorInfo(monitor, ref info))
                    {
                        RECT work = info.rcWork;
                        RECT mon = info.rcMonitor;

                        mmi.ptMaxPosition.X = work.left - mon.left;
                        mmi.ptMaxPosition.Y = work.top - mon.top;
                        mmi.ptMaxSize.X = work.right - work.left;
                        mmi.ptMaxSize.Y = work.bottom - work.top;
                        mmi.ptMaxTrackSize.X = mmi.ptMaxSize.X;
                        mmi.ptMaxTrackSize.Y = mmi.ptMaxSize.Y;
                    }
                }

                Marshal.StructureToPtr(mmi, lParam, true);
                handled = true;
            }
            return IntPtr.Zero;
        }

        private void OnTitleBarDrag(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
            {
                OnMaximize(sender, e);
                return;
            }
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                try { DragMove(); } catch { }
            }
        }

        // ════════════════ 标题栏收起 / 展开（R114）════════════════

        /// <summary>标题栏按钮：鼠标点击（UIA Invoke 同样走这里）。</summary>
        private void OnToggleCollapse(object sender, RoutedEventArgs e) { SetCollapsed(!_collapsed); }

        /// <summary>
        /// 收起内容只留标题栏，或展开回收起前的尺寸。状态只放内存、不写注册表（启动永远展开）。
        /// <para>
        /// 🔴 关键：高度必须 **MinHeight = MaxHeight = 38 同时锁死**。只设 MinHeight=0 + Height=38
        /// 的话，WPF 布局在下一轮事件里会把隐藏内容区仍占的尺寸算回来，窗口被撑回几百像素
        /// （参考项目 Qt 版实测 38 → 381，WPF 同理）。展开时反过来：先解 MaxHeight，再设 Height，
        /// 最后才抬 MinHeight，否则会被 38 的上限夹住 / 先撑到最小高度再缩，肉眼可见地跳一下。
        /// </para>
        /// </summary>
        private void SetCollapsed(bool on)
        {
            if (on == _collapsed) return;

            if (on)
            {
                // 最大化态改 Height 无效，先还原；还原尺寸就是记忆下来的展开高度。
                if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;

                _expandedHeight = Height;
                _expandedMinHeight = MinHeight;

                if (WorkGrid != null) WorkGrid.Visibility = Visibility.Collapsed;
                if (StatusPane != null) StatusPane.Visibility = Visibility.Collapsed;

                // 先降下限再压上限：MaxHeight(38) < MinHeight(640) 时直接设会被夹。
                MinHeight = CollapsedWindowHeight;
                MaxHeight = CollapsedWindowHeight;
                Height = CollapsedWindowHeight;
            }
            else
            {
                MaxHeight = double.PositiveInfinity;
                double h = _expandedHeight > 0 ? _expandedHeight : NormalWindowHeight;
                double minH = _expandedMinHeight > 0 ? _expandedMinHeight : 640;
                Height = Math.Max(minH, h);
                MinHeight = minH;

                if (WorkGrid != null) WorkGrid.Visibility = Visibility.Visible;
                if (StatusPane != null) StatusPane.Visibility = Visibility.Visible;
            }

            _collapsed = on;
            UpdateCollapseIcon();
            _core.AppendLog(on ? "窗口已收起，只留标题栏（点标题栏上的 ⌄ 展开）" : "窗口已展开");
        }

        private void UpdateCollapseIcon()
        {
            if (BtnCollapse == null || CollapseIcon == null) return;
            CollapseIcon.Data = Geometry.Parse(_collapsed
                ? "M1,4 L6,9 L11,4"    // ⌄ 展开：内容从标题栏往下展开
                : "M1,7 L6,2 L11,7");   // ⌃ 收起：内容往上折叠进标题栏
            BtnCollapse.ToolTip = _collapsed
                ? "展开内容（恢复收起前的窗口大小）"
                : "收起内容，只留标题栏（再点一次展开）";
        }

        private void OnMinimize(object sender, RoutedEventArgs e) { WindowState = WindowState.Minimized; }

        private void OnMaximize(object sender, RoutedEventArgs e)
        {
            // 收起态下最大化会被 38 的 Height 锁夹住，还原后形态也乱；先展开再按用户意图切换。
            if (_collapsed) SetCollapsed(false);
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            UpdateMaxIcon();
        }

        private void OnStateChanged(object sender, EventArgs e)
        {
            // Win+↑ / Aero Snap / 系统菜单最大化都不经过标题栏按钮。收起态下若被这样最大化，
            // 整屏只剩一条标题栏的内容、还原后又被 640 下限夹住 —— 这里直接展开回正常形态。
            if (_collapsed && WindowState == WindowState.Maximized) SetCollapsed(false);
            UpdateMaxIcon();
        }

        private void UpdateMaxIcon()
        {
            // BtnMax 的 Content 直接就是 Path（不是包着 Grid），这里按实际结构取，别再强转 Grid。
            var p = BtnMax.Content as System.Windows.Shapes.Path;
            if (p == null) return;

            p.Data = System.Windows.Media.Geometry.Parse(WindowState == WindowState.Maximized
                ? "M2,0 H11 V9 H0 V2 M0,2 H9 V11"
                : "M0,0 H11 V11 H0 Z");
        }

        private void OnClose(object sender, RoutedEventArgs e)
        {
            _core.Probe.AbortAllDetect();
            Close();
        }

        // ════════════════ 导航 ════════════════

        private void OnNavChanged(object sender, RoutedEventArgs e)
        {
            // XAML 解析阶段就会触发一次 Checked（此时 PageHost 还没创建），先退出
            if (PageHost == null) return;

            var rb = sender as RadioButton;
            if (rb == null || !rb.IsChecked.GetValueOrDefault()) return;

            if (rb == NavCompress) Navigate("compress");
            else if (rb == NavBatch) Navigate("batch");
            else if (rb == NavQueue) Navigate("queue");
            else if (rb == NavVmaf) Navigate("vmaf");
            else if (rb == NavConfig) Navigate("config");
            else if (rb == NavLog) Navigate("log");
            else if (rb == NavCommand) Navigate("command");
        }

        /// <summary>
        /// 切到压缩页，并把代码侧刚改的参数回灌到控件上（R102：画质评估页「填入压缩页」）。
        /// <para>
        /// 压缩页是懒加载、只 new 一次 —— 只切页不同步，控件还停在旧值，
        /// 用户看到的是「填入了但没变」。
        /// </para>
        /// </summary>
        public void GoToCompress()
        {
            NavCompress.IsChecked = true;
            if (_compress == null) return;
            _compress.SyncQualityFromCore();
            _compress.SyncScaleFromCore();
        }

        private void Navigate(string page)        {
            if (_currentPage == page && PageHost.Content != null) return;
            _currentPage = page;

            switch (page)
            {
                case "batch":
                    if (_batch == null) { _batch = new BatchView(); _batch.ApplyCompactMode(_compact); }
                    PageHost.Content = _batch;
                    break;
                case "queue":
                    if (_queue == null) { _queue = new QueueView(); _queue.ApplyCompactMode(_compact); }
                    PageHost.Content = _queue;
                    break;
                case "vmaf":
                    if (_vmafView == null) { _vmafView = new VmafView(); _vmafView.ApplyCompactMode(_compact); }
                    PageHost.Content = _vmafView;
                    break;
                case "config":
                    if (_config == null)
                    {
                        _config = new ConfigView();
                        _config.OptionsChanged += () =>
                        {
                            // 这里**只**刷新预览宽度（图框适应 CHECKBOX1 会影响它）。
                            // 目标文件名（含后缀改名）只在 ①序号变化 ②载入文件 ③目标已存在
                            // 这三处重算 —— 唯一例外是 R106 的「输出文件夹」：它按定义就要
                            // 压过目标文件里的文件夹路径，所以改完立刻重算一次目标框。
                            if (_compress != null)
                            {
                                ApplyPreviewWidth();
                                // R92：编码 / 画质也可能在配置页被改过，压缩页那行跟着刷
                                _compress.SyncQualityFromCore();
                                // R106：输出文件夹（勾选 / 取消 / 改路径）→ 目标框跟着换目录
                                _compress.ReapplyOutputDir();
                            }
                            // 「清空配置缓存」会把注册表整个删掉（含 TOP_MOST），置顶状态跟着复位
                            ApplyTopMost(AppSettings.GetBool("TOP_MOST"));
                        };
                        _config.ApplyCompactMode(_compact);
                    }
                    // R83：拖入 .m3u8 / 其它文件会自动开关「允许加载扩展名（本地 m3u8 专用）」，
                    // 配置页是懒加载且只 new 一次 —— 不在这里同步，复选框会停在构造时的旧值，
                    // 和实际生效的行为不一致。
                    _config.SyncM3u8FromCore();
                    // R92：压缩页可能改过输出编码 / 画质，配置页的下拉也要跟上
                    _config.SyncQualityFromCore();
                    PageHost.Content = _config;
                    break;
                case "log":
                    if (_log == null) { _log = new LogView(); _log.ApplyCompactMode(_compact); }
                    PageHost.Content = _log;
                    break;
                case "command":
                    if (_command == null) { _command = new CommandView(); _command.ApplyCompactMode(_compact); }
                    PageHost.Content = _command;
                    break;
                default:
                    if (_compress == null)
                    {
                        _compress = new CompressView();
                        // 页面是懒加载的：启动时若已经是极简模式，_compress 还不存在，
                        // 这里补一次，免得第一次进压缩页还是普通尺寸的时间轴。
                        _compress.ApplyCompactMode(_compact);
                        // 极简模式下截点卡默认隐藏：点了「截点 +」才露出来（对齐旧版 button18_Click）
                        _compress.SlicePointAdded += OnSlicePointAdded;
                        _compress.SlicePointsCleared += OnSlicePointsCleared;
                        // 时间轴在压缩页里、页面又是懒加载的：建出来就挂上「游标变化 → 回写选中截点」
                        HookSlicePointEdit();
                    }
                    PageHost.Content = _compress;
                    // 页面被摘出 / 挂回视觉树后，预览图所在的 Stage 会重新走一遍布局，
                    // 但最终尺寸可能与离开前完全相同 → SizeChanged 不触发 → LayoutStage 不执行，
                    // 表现就是「切出去再切回来，预览点不动」。这里等布局跑完再主动重算一次，
                    // 并清掉可能残留的鼠标捕获 / 取点中间态。
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (ImgPreview.IsMouseCaptured) ImgPreview.ReleaseMouseCapture();
                        _picking = false;
                        _moved = false;
                        HideSelRect();
                        LayoutStage();
                        UpdateCropOverlay();
                    }), System.Windows.Threading.DispatcherPriority.Loaded);
                    break;
            }
        }

        // ════════════════ 状态栏 ════════════════

        private void OnProgress(int value, string percent, string detail)
        {
            if (value < 0) value = 0;
            if (value > 100) value = 100;
            BarProgress.Value = value;
            LblPercent.Text = string.IsNullOrEmpty(percent) ? value + "%" : percent;
            LblDetail.Text = detail ?? "";
        }

        private void OnStatus(string text) { LblStatus.Text = text; }

        private void OnSelectionChanged(string begin, string end)
        {
            string text;
            double a, b;
            if (FileHelper.TryParseTimeText(begin, out a) && FileHelper.TryParseTimeText(end, out b) && b > a)
                text = "选区：" + FileHelper.MsToClock(b - a) + "（" + FileHelper.MsToTimeText(b - a) + "）";
            else
                text = "选区：—";

            LblSelection.Text = text;
            LblMediaSelection.Text = text;
            UpdateMediaTip();
        }

        /// <summary>
        /// 二·4 状态栏媒体信息的**合并** ToolTip：四项一起显示，
        /// 而不是鼠标停在哪个上只显示那一个（那栏窄，常常只露半截）。
        /// 二·5：四项**每项一行** —— 之前单行太长，超出 ToolTip 模板 MaxWidth=460 的部分被裁。
        /// </summary>
        private void UpdateMediaTip()
        {
            if (MediaTip == null) return;
            MediaTip.Text = LblSize.Text + "\n" + LblResolution.Text + "\n"
                          + LblDuration.Text + "\n" + LblSelection.Text;
        }

        // ════════════════ 视频 / 预览 ════════════════

        private void OnVideoLoaded(string path, double durationMs, int w, int h)
        {
            LblNoPreview.Visibility = Visibility.Collapsed;
            Stage.Visibility = Visibility.Visible;

            try
            {
                if (File.Exists(path))
                    LblSize.Text = "大小：" + FileHelper.FormatSize(new FileInfo(path).Length);
                else
                    LblSize.Text = "大小：—";
            }
            catch { LblSize.Text = "大小：—"; }

            LblResolution.Text = w > 0 ? "尺寸：" + w + " × " + h : "尺寸：—";
            LblDuration.Text = durationMs > 0 ? "时长：" + FileHelper.MsToClock(durationMs) : "时长：—";

            // 右侧「媒体信息」卡与状态栏那行保持同一份内容（普通模式两张都显示）
            LblMediaSize.Text = LblSize.Text;
            LblMediaResolution.Text = LblResolution.Text;
            LblMediaDuration.Text = LblDuration.Text;
            UpdateMediaTip();

            ApplyPreviewWidth();
            if (_playlistOpen) RebuildPlaylist(path);   // R111：切集 / 换目录后列表跟着换，并选中当前项
            _core.RequestPreview(0);

            // 预览策略按「本视频」重算过了（载入时按像素率预判），徽标跟着最终结论走
            ShowPreviewStrategy(_core.HeavyPreview);

            // 探测结束（此时抓帧已经在跑），交回给抓帧那一路决定转圈何时收
            _mediaLoading = false;
            UpdatePreviewBusy();

            UpdateCodecBadge();
        }

        /// <summary>
        /// 标题栏编码徽标（R86，R88 改为只看**输入**）：源文件的编码格式 + 编码器
        /// （<c>H.264 / AVC · x264</c>、<c>H.265 / HEVC · NVENC（GPU）</c>）。
        /// <para>
        /// 编码器名来自视频流的 <c>encoder</c> 元数据标签（MP4 小写 / MKV 大写都读），
        /// 这是判「CPU 软编 / GPU 硬编」的唯一可靠依据 —— 勾不勾 NVENC 是**输出**的事，
        /// 跟源文件无关，所以这里完全不看 <see cref="AppCore.UseNvenc"/>。
        /// </para>
        /// </summary>
        private void UpdateCodecBadge()
        {
            if (BdCodec == null || LblCodec == null) return;

            string tip;
            string text = AppCore.CodecBadgeText(_core.SourceCodec, _core.SourceEncoder,
                                                 _core.InputIsImage, out tip);

            LblCodec.Text = text;
            BdCodec.ToolTip = tip.Length > 0 ? tip : null;
            BdCodec.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        // ════════════════ 预览策略提示（R59：轻量预览） ════════════════

        /// <summary>
        /// 重视频自动降级时，在预览框左上角挂一个「轻量预览」徽标 —— 让用户知道
        /// 「这个片子卡不是坏了，是已经自动换了省资源的策略」。
        /// 事件可能从取帧线程抛来，统一转到 UI 线程处理。
        /// </summary>
        private void OnPreviewStrategyChanged(bool heavy)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => OnPreviewStrategyChanged(heavy)));
                return;
            }
            ShowPreviewStrategy(heavy);
        }

        private void ShowPreviewStrategy(bool heavy)
        {
            BdPreviewMode.Visibility = heavy ? Visibility.Visible : Visibility.Collapsed;

            if (_compress != null)
            {
                if (heavy)
                    // 提示行也写一句（极简模式那行是收起的，徽标仍然在预览框上）
                    _compress.ShowPreviewStrategyHint("该视频较大，已切换为降级预览：拖动时不解码，松手才补精确帧，后台在铺预览缓存");
                else
                    _compress.ClearPreviewStrategyHint();     // 换回普通视频 → 把这句话收掉
            }
        }

        // ════════════════ 预览缓存进度（R60 / R61：就绪常驻） ════════════════

        /// <summary>
        /// 右下角「缓存 42% · 磁盘」。0~99 显示进度；到 100 变成「缓存就绪」并**常驻**（不再自动收起，
        /// 用户要能一直看到这份缓存已经可用）；-1（没开缓存 / 普通视频）直接收起。
        /// 后缀区分在铺哪一种缓存（R72）：磁盘那路开着 → 「·磁盘」；只有「内存区间=全片」在铺 → 「·内存」。
        /// R73：·内存 时旁边显示「存入磁盘」按钮 —— 内存里的成果可以手动落成 .fpc。
        /// </summary>
        private void OnPreviewCacheProgress(int pct)
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(() => OnPreviewCacheProgress(pct)));
                return;
            }

            if (pct < 0)
            {
                BdCacheProgress.Visibility = Visibility.Collapsed;
                BtnSaveMemCache.Visibility = Visibility.Collapsed;
                BtnMemFullCache.Visibility = Visibility.Collapsed;
                return;
            }

            BdCacheProgress.Visibility = Visibility.Visible;
            string kind = " · " + _core.CacheProgressKind;
            // 「存入磁盘」（R78 再收紧）：**缓存就绪（100%）才给** —— 有百分比还没满的时候
            // 只给「全片内存缓存」（先补满缺口），两个按钮不同时出现：
            //   缓存 xx% · 内存  → [全片内存缓存]
            //   缓存就绪 · 内存  → [存入磁盘]
            //   缓存就绪 · 磁盘  → 都不给（已经在盘上了）
            bool canSave = _core.CacheProgressKind == "内存"
                && pct >= 100
                && _core.MemoryCacheFrameCount > 0;
            BtnSaveMemCache.Visibility = canSave ? Visibility.Visible : Visibility.Collapsed;
            // 「全片内存缓存」（R76）：整片还没铺、内存也没满过时给；点了 / 档位全片 / 已铺满 → 藏
            BtnMemFullCache.Visibility = _core.MemoryFullButtonVisible
                ? Visibility.Visible : Visibility.Collapsed;
            if (pct >= 100)
            {
                LblCacheProgress.Text = "缓存就绪" + kind;
                LblCacheProgress.Foreground = (System.Windows.Media.Brush)FindResource("B.Green");
            }
            else
            {
                LblCacheProgress.Text = "缓存 " + pct + "%" + kind;
                LblCacheProgress.Foreground = (System.Windows.Media.Brush)FindResource("B.Text");
            }
        }

        /// <summary>
        /// 「全片内存缓存」（R76）：拖拽条上拖出来的缓存总有零散小缺口（悬浮单帧彼此隔得远，
        /// 合并显示看不出来），点一下把整片剩余缺口按取样网格全部铺进内存 ——
        /// 右下角百分比随之爬到 100、报「缓存就绪 · 内存」；之后「存入磁盘」可整片落盘。
        /// </summary>
        private void OnStartMemoryFullCache(object sender, RoutedEventArgs e)
        {
            _core.StartMemoryFullCache();
            // 立刻把按钮藏掉（等下一次进度事件来重算也行，但点了马上消失更干脆）
            BtnMemFullCache.Visibility = Visibility.Collapsed;
        }

        /// <summary>
        /// 「存入磁盘」（R73）：把内存里的预览帧写进 .fpc。写完 RaiseCacheProgress 会把
        /// 进度条刷成「·磁盘」、按钮自动藏起来。带滤镜（旋转/翻转）时核心直接拒绝。
        /// </summary>
        private void OnSaveMemCacheToDisk(object sender, RoutedEventArgs e)
        {
            int n = _core.SaveMemoryCacheToDisk();
            if (n < 0)
            {
                LblCacheProgress.Text = "带滤镜的画面不能落盘";
                return;
            }
            // n==0 = 磁盘上已经有了（都存过），进度条照常刷新即可
        }

        // ════════════════ 预览「处理中」转圈 ════════════════

        /// <summary>开始载入新文件：先撤掉上一部视频的旧画面，再显示转圈</summary>
        private void OnMediaLoading(string path)
        {
            _frame = null;
            ImgPreview.Source = null;
            CropRect.Visibility = Visibility.Collapsed;
            Stage.Visibility = Visibility.Collapsed;
            LblNoPreview.Visibility = Visibility.Visible;
            LblPreviewTime.Text = "";

            _mediaLoading = true;
            UpdatePreviewBusy();
        }

        private void OnPreviewBusyChanged(bool busy)
        {
            _previewCapturing = busy;
            UpdatePreviewBusy();
        }

        private void UpdatePreviewBusy()
        {
            if (_mediaLoading)
            {
                // 载入要探测好几个 ffprobe，直接显示，不必等阈值
                _busyDelay.Stop();
                ShowPreviewBusy(true);
                return;
            }

            if (_previewCapturing)
            {
                // 能走到这里已经是「停稳了还没等到图」（拖动途中 AppCore 不会举手），
                // 只再防抖一小会儿，免得一次正常抓帧闪一下遮罩。
                if (PreviewBusy.Visibility != Visibility.Visible)
                {
                    _busyDelay.Stop();
                    _busyDelay.Start();
                }
                return;
            }
            _busyDelay.Stop();
            ShowPreviewBusy(false);
        }

        private void ShowPreviewBusy(bool on)
        {
            if (on)
            {
                if (PreviewBusy.Visibility == Visibility.Visible) return;
                PreviewBusy.Visibility = Visibility.Visible;

                var anim = new DoubleAnimation(0, 360, new Duration(TimeSpan.FromMilliseconds(850)))
                {
                    RepeatBehavior = RepeatBehavior.Forever
                };
                SpinRotate.BeginAnimation(RotateTransform.AngleProperty, anim);
                return;
            }

            if (PreviewBusy.Visibility != Visibility.Visible) return;
            SpinRotate.BeginAnimation(RotateTransform.AngleProperty, null);
            SpinRotate.Angle = 0;
            PreviewBusy.Visibility = Visibility.Collapsed;
        }

        /// <summary>
        /// 窗口级兜底：压缩裁剪页在前台时，← / → 逐帧微调、PgUp / PgDn 大跨度跳转都交给它处理。
        /// 刚启动时焦点可能还落在窗口本身（不在页面内），页面级 PreviewKeyDown 收不到，只能这里接一手。
        /// </summary>
        private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Handled) return;

            // 配置页正在等用户按键改快捷键：窗口级先接一手（捕获期间焦点可能在键位格上，
            // 也可能还在窗口根上，挂在按钮自己身上只能覆盖前一种）。
            if (_config != null && ReferenceEquals(PageHost.Content, _config) && _config.TryCaptureHotkey(e))
            {
                e.Handled = true;
                return;
            }

            if (_compress == null || !_compress.IsLoaded || !_compress.IsVisible) return;
            if (!ReferenceEquals(PageHost.Content, _compress)) return;

            if (_compress.HandleTimelineKey(e)) e.Handled = true;
        }

        /// <summary>
        /// 窗口级松键兜底（R81）：把按住方向键 / PgUp / PgDn 期间的最后落点补成精确帧。
        /// 只认「有没有待办」，不认键位，所以在任何焦点状态下调都是安全的。
        /// </summary>
        private void OnWindowPreviewKeyUp(object sender, KeyEventArgs e)
        {
            if (_compress == null) return;
            if (!ReferenceEquals(PageHost.Content, _compress)) return;
            _compress.HandleTimelineKeyUp(e);
        }

        /// <summary>「图框适应」：横向视频把预览列加宽。基准宽度随极简模式切换</summary>
        private void ApplyPreviewWidth()
        {
            if (!_previewZoom && MainCol != null && MainCol.ActualWidth > 1) _mainBaseWidth = MainCol.ActualWidth;
            bool widen = _core.FrameFitWindow && _core.VideoWidth > _core.VideoHeight && _core.VideoWidth > 0;
            double normal = _compact ? CompactPreviewWidth : NormalPreviewWidth;
            double wide = _compact ? CompactPreviewWideWidth : NormalPreviewWideWidth;
            // R111：放大预览时「图框适应」要按可用高度把画面撑大（用户：「放大预览时图框适应
            // 加宽预览没有匹配」）。普通档才做 —— 极简窗口本来就只有 236 宽，硬撑没意义。
            if (widen && _previewZoom && !_compact) wide = ZoomPreviewWidth();
            double before = double.IsNaN(PreviewCol.Width.Value) ? normal : PreviewCol.Width.Value;
            double after = widen ? wide : normal;
            // 放大预览时宽度是按「高度 × 比例」算的，不是固定 420：允许收窄回 420 以外的正常值。
            if (after < normal) after = normal;
            PreviewCol.Width = new GridLength(after);

            // 预览列因「图框适应」被加宽时，窗口同步补上差额 ——
            // 否则预览一宽就从主内容列里抢走宽度：极简下把「剪辑 … 截点 +」那一行挤断，
            // 普通下把左列卡片挤出视口（内容定宽，被挤就要出横向滚动条）。
            // ⚠ `ApplyCompactMode` 在设窗口宽时已经把 `CompactPreviewExtra()`（即这段差额）
            //    算进去了。若此时再补一次就是**重复加宽**（窗口白鼓 56px，主列反而被挤窄），
            //    所以刚由 ApplyCompactMode 显式设过宽度后，这里只记基准不再补。
            if (!IsWindowMaximized() && Math.Abs(after - before) > 0.5 && !_skipPreviewWidthDelta)
            {
                // 一·2（R47）：这是「图框适应」—— 载入横向视频时预览列加宽，窗口同步向右加宽
                // 同样差额（左边缘不动 → 左侧内容不会被挤窄）。用户明确保留这一条，
                // 除此之外窗口尺寸不再自动变化。
                Width = Math.Max(MinWidth, Width + (after - before));

                // R111：放大预览可能把窗口顶到屏幕右边缘外 —— 往左挪一点让它整块留在屏内
                // （只挪位置、不再改尺寸；挪不动就说明宽度已经到极限，交给 ZoomPreviewWidth 先夹好）。
                if (IsWindowMaximized() == false)
                {
                    // 用 WPF 自己的逻辑工作区（见 ZoomPreviewWidth 里的单位说明）
                    Rect work = SystemParameters.WorkArea;
                    if (Left + Width > work.Right)
                    {
                        double shift = Math.Min(Left - work.Left, Left + Width - work.Right);
                        if (shift > 0) Left -= shift;
                    }
                }
            }
            _skipPreviewWidthDelta = false;
            if (_playlistOpen) ApplyPlaylistWidth();   // 预览列变宽 → 列表要让出的空间跟着变
        }

        /// <summary>
        /// 放大预览时的「图框适应」目标宽度：按预览框可用高度反算 —— 画面能有多大就给多宽。
        /// <para>
        /// 上限有两道：① <see cref="PreviewColMax"/>；② **屏幕工作区** —— 窗口不能比屏幕还宽，
        /// 所以先减掉「除预览列以外的所有列」，剩下的才是预览列能给的最大值。
        /// 实测 1920×1080 / 125% 缩放：窗口最多约 1536 逻辑宽，预览列从 420 能长到约 656。
        /// </para>
        /// </summary>
        private double ZoomPreviewWidth()
        {
            if (_core.VideoWidth <= 0 || _core.VideoHeight <= 0) return NormalPreviewWideWidth;

            // 预览列 → 画面本体要扣掉的装饰：PreviewPane 左右 Margin(8+14) +
            // 卡片放大态左右内边距(4+4) + StageHost 边框(1+1)
            const double chrome = 8 + 14 + 4 + 4 + 2;

            double availH = StageHost != null && StageHost.ActualHeight > 1 ? StageHost.ActualHeight : 520;
            double want = availH * (_core.VideoWidth / (double)_core.VideoHeight) + chrome;

            // 🔴 用户红线：**剪辑面板（主内容列）的大小一点都不能动**。
            // 所以按「非放大状态下记下的主列基准宽」扣（_mainBaseWidth），不能读 ActualWidth ——
            // 一旦主列被压过一次，ActualWidth 变小 → cap 变大 → 再压，会滚成恶性循环。
            double mainW = _mainBaseWidth > 1
                ? _mainBaseWidth
                : Math.Max(NormalMainMinWidth,
                           (_compact ? CompactWindowWidth : NormalWindowWidth)
                           - (_compact ? 44 : NormalNavWidth)
                           - (_compact ? CompactPreviewWidth : NormalPreviewWidth) - 4);
            double other = LenOf(NavCol) + mainW + LenOf(SlicesCol)
                           + (_playlistOpen ? LenOf(PlaylistCol) : 0) + 4;

            // 🔴 用户定的一条：**窗口总宽最多屏幕的 2/3**，不必要撑满。
            // 单位：SystemParameters.WorkArea 给的是 WPF 逻辑宽（本机 2048 —— 实测 2560 物理 / 125%），
            // 与 Width / Left 同一套单位，直接乘 2/3 再减其他列。（别用 GetSystemMetrics / rcWork：
            // 那两个在本进程返回物理像素，混算会多 25%，预览列被算成 651、主列被压。）
            double screenLogical = SystemParameters.WorkArea.Width;
            if (screenLogical < 800) screenLogical = 2048;   // 取不到时按本机实测值兜底
            double maxWin = screenLogical * (2.0 / 3.0);
            double capCol = maxWin - other;

            return Math.Max(NormalPreviewWideWidth, Math.Min(PreviewColMax, Math.Min(want, capCol)));
        }


        // ════════════════ R111 右侧播放列表（同级目录视频）════════════════

        /// <summary>列表一行的数据（只给 Binding 用）。</summary>
        private sealed class PlaylistItem
        {
            public string Path { get; set; }
            public string Index { get; set; }
            public string Name { get; set; }
            public string Meta { get; set; }
        }

        private const double PlaylistPreferredWidth = 200;
        private const double PlaylistCompactWidth = 130;   // 极简窗口窄，列表跟着缩一档
        private const double PlaylistMinWidth = 120;

        private readonly List<PlaylistItem> _playlist = new List<PlaylistItem>();
        private bool _playlistSyncing;      // 程序改选中项时别当成用户点击去切文件
        private bool _playlistHiddenByZoom; // 放大预览时被自动收起的列表（退出放大要还原）
        private bool _suppressPlaylistToggle; // 程序改 BtnPlaylist.IsChecked 时不要当成用户点击
        /// <summary>非放大状态下的主内容列宽度（放大预览算宽度时用它，保证主列不被压）。</summary>
        private double _mainBaseWidth;

        /// <summary>
        /// 预览标题行的「☰」（ToggleButton）与列表标题行的「」都走这里。
        /// ⚠️ ToggleButton 必须挂 Checked/Unchecked 而不是只挂 Click：UIA 的 TogglePattern
        ///    与键盘空格只改 IsChecked，不触发 Click（R56 的「放大按钮只能点一次」同款坑）。
        /// </summary>
        private void OnPlaylistToggle(object sender, RoutedEventArgs e)
        {
            if (_suppressPlaylistToggle) return;
            bool on = BtnPlaylist != null && BtnPlaylist.IsChecked == true;
            SetPlaylistOpen(on);
            AppSettings.Set("PLAYLIST_OPEN", on);
        }

        private void OnPlaylistCollapse(object sender, RoutedEventArgs e)
        {
            if (_suppressPlaylistToggle) return;
            SetPlaylistOpen(false);
            AppSettings.Set("PLAYLIST_OPEN", false);
        }

        /// <summary>
        /// 展开 / 收起播放列表。
        /// <para>
        /// 🔴 只改 <c>PlaylistCol</c> 的宽度，**绝不碰窗口尺寸** —— 用户红线。
        /// 展开时用的宽度是「主内容列让出多少就占多少」，主内容列永远不低于它的 MinWidth。
        /// </para>
        /// </summary>
        private void SetPlaylistOpen(bool open)
        {
            double old = PlaylistCol == null ? 0 : PlaylistCol.Width.Value;
            _playlistOpen = open;
            if (PlaylistPane != null)
                PlaylistPane.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
            // 只在真不一样时才写 IsChecked：写它会再触发 Checked/Unchecked → 递归回来
            if (BtnPlaylist != null && BtnPlaylist.IsChecked != open) BtnPlaylist.IsChecked = open;
            if (open) RebuildPlaylist(_core.InputPath);

            if (!open)
            {
                ApplyPlaylistWidth();                 // 列宽归 0
            }
            else if (PlaylistCol != null)
            {
                PlaylistCol.Width = new GridLength(PlaylistPreferredWidth);
            }

            // 展开 = 窗口向右长同样一段，收起 = 收回：主内容列的控件一个都不动
            //（跟「极简下搬截点列 +84」同一类：用户主动点出来的布局，不是程序自己变尺寸）。
            // 已经顶到屏幕工作区宽时不再加，宁可让列表窄一点，也不把窗口推出屏幕。
            double now = PlaylistCol == null ? 0 : PlaylistCol.Width.Value;
            double delta = now - old;
            if (!IsWindowMaximized() && Math.Abs(delta) > 0.5)
            {
                double cap = SystemParameters.WorkArea.Width;
                if (delta > 0 && Width + delta > cap) delta = Math.Max(0, cap - Width);
                if (Math.Abs(delta) > 0.5) Width = Math.Max(MinWidth, Width + delta);
            }
            ApplyPlaylistWidth();
        }

        private void ApplyPlaylistWidth()
        {
            if (PlaylistCol == null) return;
            if (!_playlistOpen) { PlaylistCol.Width = new GridLength(0); return; }

            double total = WorkGrid != null && WorkGrid.ActualWidth > 1 ? WorkGrid.ActualWidth : ActualWidth;
            // 用「设定值」而不是 ActualWidth：本函数常在预览列刚被改宽、布局还没跑完时调用。
            double fixedW = LenOf(NavCol) + LenOf(PreviewCol) + LenOf(SlicesCol);
            double room = total - fixedW - (MainCol == null ? 0 : MainCol.MinWidth);
            double want = _compact ? PlaylistCompactWidth : PlaylistPreferredWidth;
            double w = Math.Max(_compact ? 90 : PlaylistMinWidth, Math.Min(want, room));

            // 相等就别再赋值：本函数由 WorkGrid.SizeChanged 驱动，改列宽又会触发它 ——
            // 值稳定后不再写，天然收敛（R105 的递归布局坑就是这么踩出来的）。
            if (Math.Abs(PlaylistCol.Width.Value - w) > 0.5) PlaylistCol.Width = new GridLength(w);
        }

        private static double LenOf(ColumnDefinition col)
        {
            if (col == null) return 0;
            GridLength g = col.Width;
            if (g.IsAbsolute && !double.IsNaN(g.Value)) return g.Value;
            return col.ActualWidth;
        }

        private void OnWorkGridSizeChanged(object sender, SizeChangedEventArgs e)
        {
            // 非放大状态下记下主内容列的「正常宽度」—— 放大预览算宽度时以它为准，绝不压主列
            if (!_previewZoom && MainCol != null && MainCol.ActualWidth > 1) _mainBaseWidth = MainCol.ActualWidth;
            // R114：收起时内容区被隐藏，这里会收到一次 0 宽的 SizeChanged；别拿它重算列表宽。
            if (_playlistOpen && !_collapsed) ApplyPlaylistWidth();
        }

        /// <summary>
        /// 按「当前视频所在文件夹」重建列表（同级目录里的所有视频，按资源管理器的自然顺序）。
        /// 载入新视频 / 展开面板 / 用户点刷新都调它。
        /// </summary>
        private void RebuildPlaylist(string currentPath)
        {
            if (LstPlaylist == null) return;

            string dir = null;
            try
            {
                if (!string.IsNullOrEmpty(currentPath)) dir = Path.GetDirectoryName(currentPath);
            }
            catch { }

            if (LblPlaylistDir != null)
            {
                LblPlaylistDir.Text = string.IsNullOrEmpty(dir) ? "（未载入视频）" : dir;
                LblPlaylistDir.ToolTip = dir;
            }

            _playlist.Clear();
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                List<string> files;
                try
                {
                    files = new List<string>(Directory.EnumerateFiles(dir));
                }
                catch { files = new List<string>(); }

                files.RemoveAll(f => !LastOpenedVideo.IsVideoPath(f));
                files.Sort(NaturalNameCompare);

                for (int i = 0; i < files.Count; i++)
                {
                    string f = files[i];
                    string size = "";
                    try { size = FileHelper.FormatSize(new FileInfo(f).Length); } catch { }
                    _playlist.Add(new PlaylistItem
                    {
                        Path = f,
                        Index = (i + 1).ToString("00", System.Globalization.CultureInfo.InvariantCulture),
                        Name = Path.GetFileNameWithoutExtension(f),
                        Meta = size + (string.IsNullOrEmpty(size) ? "" : " · ") + Path.GetExtension(f).TrimStart('.').ToUpperInvariant()
                    });
                }
            }

            _playlistSyncing = true;
            try
            {
                LstPlaylist.ItemsSource = null;
                LstPlaylist.ItemsSource = _playlist;
                PlaylistItem cur = null;
                foreach (var it in _playlist)
                    if (string.Equals(it.Path, currentPath, StringComparison.OrdinalIgnoreCase)) { cur = it; break; }
                LstPlaylist.SelectedItem = cur;
                if (cur != null) LstPlaylist.ScrollIntoView(cur);
            }
            finally { _playlistSyncing = false; }

            if (LblPlaylistCount != null) LblPlaylistCount.Text = _playlist.Count.ToString();
        }

        /// <summary>资源管理器那种自然顺序（第 2 集排在第 10 集前面）。</summary>
        private static int NaturalNameCompare(string a, string b)
        {
            string x = Path.GetFileName(a) ?? "", y = Path.GetFileName(b) ?? "";
            int i = 0, j = 0;
            while (i < x.Length && j < y.Length)
            {
                if (char.IsDigit(x[i]) && char.IsDigit(y[j]))
                {
                    int si = i, sj = j;
                    while (i < x.Length && char.IsDigit(x[i])) i++;
                    while (j < y.Length && char.IsDigit(y[j])) j++;
                    string na = x.Substring(si, i - si).TrimStart('0');
                    string nb = y.Substring(sj, j - sj).TrimStart('0');
                    if (na.Length != nb.Length) return na.Length - nb.Length;
                    int c = string.CompareOrdinal(na, nb);
                    if (c != 0) return c;
                }
                else
                {
                    char ca = char.ToLowerInvariant(x[i]), cb = char.ToLowerInvariant(y[j]);
                    if (ca != cb) return ca.CompareTo(cb);
                    i++; j++;
                }
            }
            return (x.Length - i) - (y.Length - j);
        }

        private void OnPlaylistSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_playlistSyncing || _compress == null) return;
            var item = LstPlaylist.SelectedItem as PlaylistItem;
            if (item == null || string.IsNullOrEmpty(item.Path)) return;
            if (string.Equals(item.Path, _core.InputPath, StringComparison.OrdinalIgnoreCase)) return;
            _compress.SetInputFile(item.Path);       // 走统一入口：截点确认 / 输出名 / 载入全都一致
        }

        /// <summary>预览列宽可缩放范围 —— 随极简模式切换（下限与 XAML 的 PreviewCol.MinWidth 同步）</summary>
        private double PreviewColMin { get { return _compact ? CompactPreviewMinWidth : NormalPreviewMinWidth; } }
        private const double PreviewColMax = 900;

        /// <summary>
        /// 预览区滚轮缩放（对应旧工程 <c>pictureBox1_MouseWheel</c>）：
        /// 旧版是 <c>pictureBox12.Width/Height += e.Delta / 10</c> 同时
        /// <c>Form.Width/Height += e.Delta / 10</c>——画面框与窗体一起长大。
        /// 新版等价做法是同步加大预览列与窗体：预览画面本身由 <see cref="LayoutStage"/>
        /// 按容器等比重排，所以列一宽、图就跟着放大。
        /// 旧版没有上下限（缩到 0 会把窗口搞坏），这里对列宽与窗体尺寸都做了夹取；
        /// 极简模式下也允许继续缩放，下限用该模式自己的 MinWidth / MinHeight。
        /// </summary>
        private void OnPreviewWheel(object sender, MouseWheelEventArgs e)
        {
            if (_collapsed) { e.Handled = true; return; }   // R114：预览都藏了，滚轮不该改窗口尺寸
            int delta = e.Delta / 10;
            if (delta == 0) delta = e.Delta > 0 ? 1 : -1;   // 触摸板的小 delta 也要有响应

            double col = PreviewCol.Width.Value;
            if (double.IsNaN(col) || col <= 0) col = PreviewColMin;

            double target = Math.Max(PreviewColMin, Math.Min(PreviewColMax, col + delta));
            double grow = target - col;                     // 列被夹住后，窗体只跟实际增量
            if (grow == 0) { e.Handled = true; return; }

            PreviewCol.Width = new GridLength(target);

            Width = Math.Max(MinWidth, Width + grow);
            Height = Math.Max(MinHeight, Height + grow);

            e.Handled = true;
        }

        private void OnPreviewFrame(BitmapSource frame)
        {
            if (frame == null) return;

            int t0 = Environment.TickCount;

            _frame = frame;
            ImgPreview.Source = frame;
            LblNoPreview.Visibility = Visibility.Collapsed;
            Stage.Visibility = Visibility.Visible;
            LblPreviewTime.Text = _core.LastPreviewTimeText ?? "";

            LayoutStage();
            UpdateCropOverlay();

            if (AppCore.DbgEnabled) _core.NoteUiFrame(Environment.TickCount - t0);
        }

        private void OnStageSizeChanged(object sender, SizeChangedEventArgs e)
        {
            LayoutStage();
            // 🔴 这里**不要**顺手重算红框（R105 踩过）：UpdateCropOverlay 会改 CropRect 的
            //    尺寸/可见性 → 回头再触发一次布局。挂在 CardPreview 的 SizeChanged 上，
            //    启动阶段能把窗口挤成「极简宽度 + 普通最小宽度」= 1060×640（整页挤乱），
            //    异步（DispatcherPriority.Render）也照样跑偏。红框只在换帧时重画就够了
            //    （见 OnPreviewFrame）—— 用户要的是"红框跟取点对得上"，不是"拖窗口时跟着动"。
        }

        /// <summary>按等比缩放把画面放进预览区，并记录缩放比例用于坐标换算</summary>
        private void LayoutStage()
        {
            if (_frame == null) return;

            double availW = StageHost.ActualWidth - 2;
            double availH = StageHost.ActualHeight - 2;
            if (availW <= 4 || availH <= 4) return;

            double scale = Math.Min(availW / _frame.PixelWidth, availH / _frame.PixelHeight);
            if (scale <= 0 || double.IsInfinity(scale) || double.IsNaN(scale)) return;

            _scale = scale;
            Stage.Width = Math.Max(1, Math.Round(_frame.PixelWidth * scale));
            Stage.Height = Math.Max(1, Math.Round(_frame.PixelHeight * scale));
            CropLayer.Width = Stage.Width;
            CropLayer.Height = Stage.Height;

            // 居中：`Stage` 现在挂在 `Canvas`（StageCanvas）里，Canvas 不认对齐，只能显式定位。
            // 用 Canvas 的意义见 MainWindow.xaml 里那段说明 —— 画面的显式尺寸不再回传成卡片的
            // desired 高度，卡片就不会被自己的下边距挤到触发 layout clip（那样会裁掉骑线标题）。
            double cw = StageCanvas.ActualWidth > 4 ? StageCanvas.ActualWidth : availW;
            double ch = StageCanvas.ActualHeight > 4 ? StageCanvas.ActualHeight : availH;
            Canvas.SetLeft(Stage, Math.Round((cw - Stage.Width) / 2));
            Canvas.SetTop(Stage, Math.Round((ch - Stage.Height) / 2));
        }

        private void UpdateCropOverlay()
        {
            // 旋转 / 翻转后预览画面已被 ffmpeg 变换过，裁剪区的坐标（基于原始像素）不再对得上，
            // 这时不画红框（页面上也提示了"旋转为「无」时才可用裁剪区域"）。
            int rot = _core.Rotation;
            if (rot != -1 && rot != 6)
            {
                CropRect.Visibility = Visibility.Collapsed;
                HideSelRect();
                return;
            }

            if (_frame == null || _scale <= 0)
            {
                CropRect.Visibility = Visibility.Collapsed;
                return;
            }

            int w = _core.CropWidth, h = _core.CropHeight;
            if (w <= 0 || h <= 0 || (w == _core.VideoWidth && h == _core.VideoHeight))
            {
                CropRect.Visibility = Visibility.Collapsed;
                return;
            }

            CropRect.Visibility = Visibility.Visible;

            // 🔴 换算基准必须是**视频原始分辨率**，不是 `_scale`。
            //    `_scale` = Stage.Width / `_frame`.PixelWidth，而 `_frame` 是**预览帧**
            //    （AppCore.PreviewFrameWidth 只有 160~640，见预览抓帧的 -vf scale=<宽>:-2），
            //    拿它去乘原始像素坐标（CropStartX 是 0~VideoWidth 空间）会放大三到六倍 ——
            //    红框整体偏到右下角、还比实际大一圈，就是"取点后红框位置不对"。
            //    取点侧走的是 AppCore.PreviewToVideo(px * VideoWidth / shownWidth)，
            //    所以画框也必须用 Stage.Width/Height 对 VideoWidth/Height，两边同源才闭合。
            if (_core.VideoWidth <= 0 || _core.VideoHeight <= 0)
            {
                CropRect.Visibility = Visibility.Collapsed;
                return;
            }
            double sx = Stage.Width / _core.VideoWidth;
            double sy = Stage.Height / _core.VideoHeight;

            Canvas.SetLeft(CropRect, _core.CropStartX * sx);
            Canvas.SetTop(CropRect, _core.CropStartY * sy);
            CropRect.Width = w * sx;
            CropRect.Height = h * sy;
        }

        // ── 取点交互：三种互斥模式 ──
        //   框选   —— 按住拖出矩形，**松手时一次性**设定起点+终点；单击（没拖动）什么都不做
        //   取起点 —— 松手位置只写起点，绝不碰终点
        //   取终点 —— 松手位置只写终点，绝不碰起点
        //
        // 旧实现在 MouseDown 里无条件执行 SetCropByPreviewPoint(..., isStart: true)，
        // 也就是**只要在预览上按下鼠标就先改起点**。于是「取终点」模式下想圈终点，
        // 手一按下去就把刚取好的起点顶到鼠标处（起点被"收"到终点左上），
        // 表现出来就是"取点异常 / 取终点起点会归零"。现在按下不动任何参数，
        // 且同时改两个点的机会只剩"框选拖拽"这一条显式路径。
        private enum PickMode { Box, Start, End }

        private PickMode CurrentPickMode
        {
            get
            {
                if (BtnPickStart.IsChecked == true) return PickMode.Start;
                if (BtnPickEnd.IsChecked == true) return PickMode.End;
                return PickMode.Box;
            }
        }

        /// <summary>切换取点模式：收起残留的框选矩形</summary>
        private void OnPickModeChanged(object sender, RoutedEventArgs e)
        {
            _picking = false;
            HideSelRect();
        }

        private void OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
        {
            if (_frame == null) return;

            // 旋转 / 翻转后预览画面与原图像素坐标不再一一对应，禁止在预览上取裁剪点
            int rot = _core.Rotation;
            if (rot != -1 && rot != 6) return;

            _pickOrigin = e.GetPosition(ImgPreview);
            _picking = true;
            _moved = false;
            HideSelRect();
            ImgPreview.CaptureMouse();
            e.Handled = true;
        }

        private void OnPreviewMouseMove(object sender, MouseEventArgs e)
        {
            if (!_picking) return;

            Point p = e.GetPosition(ImgPreview);
            if (!_moved && (Math.Abs(p.X - _pickOrigin.X) > 3 || Math.Abs(p.Y - _pickOrigin.Y) > 3))
                _moved = true;

            // 只有「框选」在拖动期间画实时矩形（只是视觉反馈，不改参数）；
            // 单点模式拖动期间一律不动参数，彻底杜绝"拖着拖着把另一个点带跑了"。
            if (_moved && CurrentPickMode == PickMode.Box) ShowSelRect(_pickOrigin, p);
        }

        private void OnPreviewMouseUp(object sender, MouseButtonEventArgs e)
        {
            if (!_picking) return;
            _picking = false;
            if (ImgPreview.IsMouseCaptured) ImgPreview.ReleaseMouseCapture();

            Point p = ClampToStage(e.GetPosition(ImgPreview));
            PickMode mode = CurrentPickMode;
            HideSelRect();

            switch (mode)
            {
                case PickMode.Box:
                    // 没拖动 = 单击：框选模式下忽略（这正是"不容易误触"的关键，
                    // 想微调起止点请切到「取起点 / 取终点」）
                    if (!_moved) return;

                    Point a = ClampToStage(_pickOrigin);
                    // 拖出的框太小也按误触处理，免得手抖留下一小块裁剪区
                    if (Math.Abs(p.X - a.X) < 6 || Math.Abs(p.Y - a.Y) < 6) return;

                    _core.SetCropRectByPreviewPoints(a.X, a.Y, p.X, p.Y, Stage.Width, Stage.Height);
                    break;

                case PickMode.Start:
                    _core.SetCropByPreviewPoint(p.X, p.Y, Stage.Width, Stage.Height, true);
                    break;

                default:
                    _core.SetCropByPreviewPoint(p.X, p.Y, Stage.Width, Stage.Height, false);
                    break;
            }
        }

        /// <summary>把预览坐标收进画面范围内（鼠标可能拖到图片外）</summary>
        private Point ClampToStage(Point p)
        {
            double w = Stage.Width, h = Stage.Height;
            return new Point(Math.Max(0, Math.Min(w, p.X)), Math.Max(0, Math.Min(h, p.Y)));
        }

        /// <summary>框选进行中的实时矩形（两个对角自动归一化）</summary>
        private void ShowSelRect(Point a, Point b)
        {
            a = ClampToStage(a);
            b = ClampToStage(b);

            Canvas.SetLeft(SelRect, Math.Min(a.X, b.X));
            Canvas.SetTop(SelRect, Math.Min(a.Y, b.Y));
            SelRect.Width = Math.Abs(b.X - a.X);
            SelRect.Height = Math.Abs(b.Y - a.Y);
            SelRect.Visibility = Visibility.Visible;
        }

        private void HideSelRect()
        {
            SelRect.Visibility = Visibility.Collapsed;
        }

        // ════════════════ 截点与切片合并 ════════════════

        private void OnSlicePointsChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            // 编辑会话里是**我们自己在原地替换**某个截点的时间（Replace，结构没变）。
            // 这时千万不能重建：重建会把整张列表重铺一遍，选中态、浮出的 ✕ 一起被冲掉，
            // 拖动时间轴就会「每动一下选中就丢」。界面上的时间文本走 SliceRow 的 INPC 单独刷新。
            if (_ptEditWriting) return;

            RebuildSliceRows();
            UpdateSliceHint();
        }

        /// <summary>把扁平截点串两两打包成「一段一行」；落单的那个截点单独占一行、标「待配对」</summary>
        private void RebuildSliceRows()
        {
            // 结构变了（增删 / 清空 / 导入 / 重排 / 换文件）—— 编辑会话记的扁平下标可能已经失效，
            // 先收尾（清高亮 + 把时间轴还回去），再重铺列表。
            EndSlicePointEdit();

            IList<string> pts = _core.SlicePoints;

            _sliceRows.Clear();

            int seg = 0;
            for (int i = 0; i + 1 < pts.Count; i += 2)
                _sliceRows.Add(new SliceRow
                {
                    Index = ++seg,
                    Start = pts[i],
                    End = pts[i + 1],
                    StartPointIndex = i,
                    EndPointIndex = i + 1
                });

            if (pts.Count % 2 == 1)
                _sliceRows.Add(new SliceRow
                {
                    Index = ++seg,
                    Start = pts[pts.Count - 1],
                    StartPointIndex = pts.Count - 1,
                    EndPointIndex = -1
                });
        }

        private void UpdateSliceHint()
        {
            int n = _core.SlicePoints.Count;
            LblSliceHint.Text = n == 0
                ? "在压缩裁剪页用「截点 +」添加时间点"
                : n + " 个截点 · " + (n % 2 == 0 ? (n / 2) + " 个片段" : "还需 1 个截点才能配对");

            // 卡片标题很短：标题行右侧还要放「导入 / 导出 / 清空」三个按钮，
            // 标题一长就会被挤到按钮下面（内侧宽度只有 ~266px）。
            // 极简模式下恒用短标题「截点」（ApplyCompactMode 同款），不看计数 ——
            // 之前这里只看计数，极简加了截点后标题变回长文本（二·6 顺带修）。
            LblSliceTitle.Text = _compact || n == 0 ? "截点" : "截点（每行一段）";
        }

        /// <summary>点行内「起点」格：选中这个截点，并把时间轴的起点游标借来同步编辑</summary>
        private void OnSliceStartClick(object sender, RoutedEventArgs e)
        {
            SliceRow row = (sender as FrameworkElement)?.DataContext as SliceRow;
            if (row == null) return;

            ToggleSlicePointEdit(row, false);
        }

        /// <summary>
        /// 点行内「终点」格：选中这个截点，同样借**起点游标**来同步编辑
        /// （截点一律由起点游标取，见「截点单点选中」一节的说明）。
        /// </summary>
        private void OnSliceEndClick(object sender, RoutedEventArgs e)
        {
            SliceRow row = (sender as FrameworkElement)?.DataContext as SliceRow;
            if (row == null || !row.IsComplete) return;

            ToggleSlicePointEdit(row, true);
        }

        private void OnClearSlices(object sender, RoutedEventArgs e)
        {
            _core.ClearSlicePoints();
            // 清空后把整列截点区收起来（旧版列表空即隐藏）
            HideSlicesColumnIfEmpty();
        }

        // ════════════════ 截点导入 / 导出 ════════════════

        /// <summary>对话框的起始目录：优先用已载入文件所在目录</summary>
        private string SliceDialogDir()
        {
            string input = _compress != null ? _compress.InputPath : null;
            if (!string.IsNullOrEmpty(input))
            {
                string dir = Path.GetDirectoryName(input);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir)) return dir;
            }
            return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        }

        /// <summary>默认文件名：源文件名 + _截点</summary>
        private string SliceDialogFileName(string ext)
        {
            string input = _compress != null ? _compress.InputPath : null;
            string name = string.IsNullOrEmpty(input) ? "截点" : Path.GetFileNameWithoutExtension(input) + "_截点";
            return name + ext;
        }

        private void OnExportSlices(object sender, RoutedEventArgs e)
        {
            if (_core.SlicePoints.Count == 0)
            {
                MessageBox.Show("截点列表是空的，没有可导出的内容", "提示",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dlg = new SaveFileDialog
            {
                Title = "导出截点",
                FileName = SliceDialogFileName(".txt"),
                InitialDirectory = SliceDialogDir(),
                Filter = "文本文件 (*.txt)|*.txt|CSV (*.csv)|*.csv|所有文件 (*.*)|*.*"
            };
            if (dlg.ShowDialog() != true) return;

            string err;
            if (_core.ExportSlicePoints(dlg.FileName, out err))
                LblSliceHint.Text = "已导出 " + _core.SlicePoints.Count + " 个截点 → " + Path.GetFileName(dlg.FileName);
            else
                MessageBox.Show("导出失败：" + err, "错误", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        private void OnImportSlices(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "导入截点",
                InitialDirectory = SliceDialogDir(),
                Filter = "文本文件 (*.txt)|*.txt|CSV (*.csv)|*.csv|所有文件 (*.*)|*.*"
            };
            if (dlg.ShowDialog() != true) return;

            bool replace = true;
            if (_core.SlicePoints.Count > 0)
            {
                var r = MessageBox.Show(
                    "列表里已有 " + _core.SlicePoints.Count + " 个截点。\n\n" +
                    "「是」= 清空后导入（推荐）\n「否」= 追加到现有截点后面",
                    "导入截点", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (r == MessageBoxResult.Cancel) return;
                replace = r == MessageBoxResult.Yes;
            }

            int added, skipped;
            string err;
            if (!_core.ImportSlicePoints(dlg.FileName, replace, out added, out skipped, out err))
            {
                MessageBox.Show("导入失败：" + err, "错误", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            LblSliceHint.Text = "已导入 " + added + " 个截点"
                + (skipped > 0 ? "，跳过 " + skipped + " 行无法识别的内容" : "")
                + (added % 2 == 0 ? "（" + (added / 2) + " 段）" : "，还需 1 个才成对");
        }

        /// <summary>点行尾的 ✕：定点删除 —— 成对的行删掉这一段，落单的行删掉那一个截点</summary>
        private void OnSliceDeleteClick(object sender, RoutedEventArgs e)
        {
            SliceRow row = (sender as FrameworkElement)?.DataContext as SliceRow;
            if (row == null) return;

            if (row.IsComplete) _core.RemoveSlicePoints(row.StartPointIndex, row.EndPointIndex);
            else _core.RemoveSlicePoints(row.StartPointIndex);
        }

        // ════════════════ 截点「单点选中」↔ 时间轴借用编辑 ════════════════
        //
        // ⚠️⚠️ 借的**永远只有起点游标（Value1）**，跟选中的是行内「起点」还是「终点」无关。
        //     因为**截点本身就是用起点游标 / 起点时间框取的**（见 CompressView.AddCurrentTimeAsSlicePoint：
        //     `_core.AddSlicePoint(TxtTime1.Text)`，而 TxtTime1 显示的就是 Value1）。
        //     终点游标（Value2）只服务于裁剪区间的另一端，从不参与取截点。
        //     ⇒ R56 首版按「起点格借起点游标、终点格借终点游标」分派是**错的**，已纠正；
        //       isEnd 现在只决定「写回哪个格子的显示值」，不决定借哪个游标。
        //
        // 语义：
        //   · 点某行的起点 / 终点格 → 那一格高亮，并在格里浮出一个只删这个点的 ✕；
        //     同时把**起点游标**借过去，定位到这个截点的时间。
        //   · 借来期间改起点游标（拖 / 键盘微调 / 时间框输入 / 滚轮调值）都同步回写这个截点，
        //     写的是选中那一端（`_ptEditIsEnd` 决定写 Start 还是 End）。
        //   · 再点一次同一格 = 取消选中：时间轴**原样还回去**（回到选中前的进度），
        //     但这个截点的新时间**保留**——借的只是游标，不是把时间轴送给他。
        //   · 点另一格 = 在会话内切换，备份值仍是最初那一份，最终还回去的永远是最初的进度。

        /// <summary>懒加载的压缩页建出来时挂一次时间轴事件（时间轴在压缩页里）</summary>
        private void HookSlicePointEdit()
        {
            if (_ptEditHooked || _compress == null) return;
            _ptEditHooked = true;
            // 只认起点游标（截点就是用它取的）—— 终点游标不参与，见本节开头那段说明
            _compress.Timeline.Value1Changed += OnSliceEditTimeline1;
        }

        /// <summary>点格子：没选中就选中（或从别的格切过来），已经选中的那一格则取消选中</summary>
        private void ToggleSlicePointEdit(SliceRow row, bool isEnd)
        {
            if (_ptEditActive && ReferenceEquals(_ptEditRow, row) && _ptEditIsEnd == isEnd)
            {
                EndSlicePointEdit();
                return;
            }
            BeginSlicePointEdit(row, isEnd);
        }

        private void BeginSlicePointEdit(SliceRow row, bool isEnd)
        {
            string text = isEnd ? row.End : row.Start;
            double ms;

            // 时间轴在压缩页里，而截点卡在主窗口 —— 没进过压缩页就没有时间轴可借。
            // 解析不了（导入的脏值）同理：保持旧的「点一下定位预览」行为就好，不进编辑态。
            if (_compress == null || !FileHelper.TryParseTimeText(text, out ms))
            {
                _core.PreviewAt(text);
                return;
            }

            HookSlicePointEdit();

            // 进入编辑会话时备份一次；会话内换格子不再覆盖，最终还的是最初那份进度
            if (!_ptEditActive)
            {
                _ptEditBackupV1 = _compress.Timeline.Value1;
                _ptEditBackupV2 = _compress.Timeline.Value2;
                _ptEditActive = true;
            }

            // 会话内换格子：把上一格的高亮收掉（两格各有独立的选中位）
            if (_ptEditRow != null && !ReferenceEquals(_ptEditRow, row))
            {
                _ptEditRow.StartSelected = false;
                _ptEditRow.EndSelected = false;
            }

            _ptEditRow = row;
            _ptEditIsEnd = isEnd;
            row.StartSelected = !isEnd;
            row.EndSelected = isEnd;

            LstSlices.SelectedItem = row;
            MoveTimelineCursorTo(ms);   // 起点游标（不分是起点格还是终点格）
        }

        /// <summary>退出编辑会话：清高亮，把时间轴还回选中前的位置（截点的新时间保留）</summary>
        private void EndSlicePointEdit()
        {
            if (!_ptEditActive) return;

            SliceRow row = _ptEditRow;
            _ptEditActive = false;
            _ptEditRow = null;
            _ptEditIsEnd = false;

            if (row != null)
            {
                row.StartSelected = false;
                row.EndSelected = false;
            }

            if (_compress == null) return;

            // 还原同样要屏蔽回写，否则「还回去」这个动作本身会被当成用户改了游标，
            // 又把刚编辑好的截点时间改写一遍。
            _ptEditSuppress = true;
            try
            {
                _compress.Timeline.Value1 = _ptEditBackupV1;
                _compress.Timeline.Value2 = _ptEditBackupV2;
            }
            finally { _ptEditSuppress = false; }
        }

        /// <summary>
        /// 把**起点游标**挪到 <paramref name="ms"/>（截点一律由起点游标取，见本节开头）。
        /// 目标与终点游标相等或落在其右边时，先把终点游标让到片尾 —— 控件的拖动逻辑有
        /// "两游标不交叉"的钳制（`_dragRaw > Value2` 会被截断，见 OnMouseMove），
        /// 不放行的话起点游标一进来就被顶住、连往右拖都拖不动。
        /// 让开的终点游标会随会话结束时的备份还原。
        /// </summary>
        private void MoveTimelineCursorTo(double ms)
        {
            var tl = _compress.Timeline;

            _ptEditSuppress = true;
            try
            {
                if (ms >= tl.Value2) tl.Value2 = tl.Maximum;
                tl.Value1 = ms;
            }
            finally { _ptEditSuppress = false; }

            // 截点跑到视野外时把它带回来（与 StepFrames 同款处理，免得"选中了却看不见游标"）
            if (ms < tl.ViewMin || ms > tl.ViewMax) tl.CenterOn(ms);
        }

        private void OnSliceEditTimeline1(object sender, EventArgs e)
        {
            // 时间轴的拖动逻辑不允许两游标交叉（拖起点游标时 `_dragRaw` 会被钳在终点游标上），
            // 截点时间就可能改不大了 —— 所以顶到终点游标的那一刻把终点游标让到片尾，
            // 后续拖动/微调/输入都自由。让开的终点游标在会话结束时随备份还原。
            //
            // ⚠️ 必须**延后**到本次输入处理结束之后再做：走时间框输入时（CompressView.CommitTime）
            //    压缩页自己的 `_suppress` 是 true，此刻改 Value2 会让它 `OnTimelineValue2` 里的
            //    文本刷新 / SetTimeRange / 预览请求全部被跳过 —— 界面停在旧值，看起来像"没让路"。
            //    排到 Background 优先级时 `_suppress` 已复位，一切照常刷新。
            if (_ptEditActive && !_ptEditSuppress && _compress != null)
            {
                var tl = _compress.Timeline;
                if (tl.Value1 >= tl.Value2 && tl.Value2 < tl.Maximum)
                {
                    double max = tl.Maximum;
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (!_ptEditActive || _compress == null) return;
                        if (_compress.Timeline.Value2 < max) _compress.Timeline.Value2 = max;
                    }), DispatcherPriority.Background);
                }
            }

            SyncSlicePointFromTimeline();
        }

        /// <summary>
        /// 起点游标被改了：把新值写回「正在编辑的那个截点」。
        /// **写哪一端由选中的格子决定**（`_ptEditIsEnd`），与游标无关 —— 两个格子都借起点游标。
        /// </summary>
        private void SyncSlicePointFromTimeline()
        {
            if (!_ptEditActive || _ptEditSuppress) return;
            if (_ptEditRow == null || _compress == null) return;

            bool isEnd = _ptEditIsEnd;
            int idx = isEnd ? _ptEditRow.EndPointIndex : _ptEditRow.StartPointIndex;
            if (idx < 0 || idx >= _core.SlicePoints.Count) return;

            string t = FileHelper.MsToTimeText(_compress.Timeline.Value1);
            if (_core.SlicePoints[idx] == t) return;

            // 就地替换：让 OnSlicePointsChanged 放行，别触发重建（重建会当场冲掉会话）
            _ptEditWriting = true;
            try { _core.SlicePoints[idx] = t; }
            finally { _ptEditWriting = false; }

            // 界面上的时间文本靠 SliceRow 的 INPC 单独刷新
            if (isEnd) _ptEditRow.End = t;
            else _ptEditRow.Start = t;
        }

        /// <summary>选中格子里浮出的 ✕：只删这一个点（不动整行），删完退出编辑会话</summary>
        private void OnSliceStartPointDelete(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            SliceRow row = (sender as FrameworkElement)?.DataContext as SliceRow;
            if (row == null) return;

            int idx = row.StartPointIndex;
            EndSlicePointEdit();          // 选中的点没了 → 会话结束，时间轴还回去
            _core.RemoveSlicePoints(idx);
        }

        /// <summary>选中格子里浮出的 ✕：只删这一个点（只删那一个终点）</summary>
        private void OnSliceEndPointDelete(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            SliceRow row = (sender as FrameworkElement)?.DataContext as SliceRow;
            if (row == null || row.EndPointIndex < 0) return;

            int idx = row.EndPointIndex;
            EndSlicePointEdit();
            _core.RemoveSlicePoints(idx);
        }

        // ════════════════ 截点行拖拽重排 ════════════════
        //
        // 截点列表是「一段一行」的打包视图，底下真正的时间点是**扁平有序**的一串，
        // 所以重排 = 把整段（2 个点）当成一个块搬到新位置，落单的那一行就是 1 个点的块；
        // 搬完把扁平串整体写回去，界面按新顺序重新打包（相邻两点仍为一段）。
        //
        // 交互与批处理页列表一致：按下先只记录，移动超过系统拖拽阈值才起拖，
        // 因此「点单元格定位」的单击不受影响。

        private void OnSliceListMouseDown(object sender, MouseButtonEventArgs e)
        {
            _sliceDragStart = e.GetPosition(null);
            _sliceDragIndex = -1;

            var item = ItemsControl.ContainerFromElement(LstSlices, e.OriginalSource as DependencyObject) as ListBoxItem;
            if (item != null && LstSlices.ItemContainerGenerator != null)
                _sliceDragIndex = LstSlices.ItemContainerGenerator.IndexFromContainer(item);
        }

        private void OnSliceListMouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || _sliceDragIndex < 0) return;

            Point now = e.GetPosition(null);
            if (Math.Abs(now.X - _sliceDragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(now.Y - _sliceDragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;

            int from = _sliceDragIndex;
            _sliceDragIndex = -1;

            var data = new DataObject(SliceRowDragFormat, from);
            DragDrop.DoDragDrop(LstSlices, data, DragDropEffects.Move);
            HideSliceDropIndicator();
        }

        private void OnSliceListDragOver(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(SliceRowDragFormat))
            {
                e.Effects = DragDropEffects.None;
                e.Handled = true;
                return;
            }

            e.Effects = DragDropEffects.Move;
            int insert = SliceInsertIndexAt(e.GetPosition(SliceDropLayer));
            if (SliceMoveTarget(e, insert) < 0) HideSliceDropIndicator();
            else ShowSliceDropIndicator(insert);
            e.Handled = true;
        }

        private void OnSliceListDragLeave(object sender, DragEventArgs e)
        {
            HideSliceDropIndicator();
        }

        private void OnSliceListDrop(object sender, DragEventArgs e)
        {
            HideSliceDropIndicator();
            e.Handled = true;

            if (!e.Data.GetDataPresent(SliceRowDragFormat)) return;

            object raw = e.Data.GetData(SliceRowDragFormat);
            int from = raw is int ? (int)raw : -1;
            if (from < 0 || from >= _sliceRows.Count) return;

            int to = SliceMoveTarget(e, SliceInsertIndexAt(e.GetPosition(SliceDropLayer)));
            if (to < 0) return;                       // 原地落下：什么也不做

            MoveSliceRow(from, to);
        }

        /// <summary>
        /// 落点 → 目标行号。鼠标 Y 落在某行上半区 = 插到该行前面、下半区 = 插到该行后面；
        /// 返回 -1 表示「移动后位置不变」（原地放下）。
        /// </summary>
        private int SliceMoveTarget(DragEventArgs e, int insert)
        {
            object raw = e.Data.GetDataPresent(SliceRowDragFormat) ? e.Data.GetData(SliceRowDragFormat) : null;
            int from = raw is int ? (int)raw : -1;
            if (from < 0) return -1;

            int to = insert > from ? insert - 1 : insert;
            if (to < 0) to = 0;
            if (to > _sliceRows.Count - 1) to = _sliceRows.Count - 1;
            return to == from ? -1 : to;
        }

        /// <summary>
        /// 鼠标 Y 落在第几行之前（0 = 第一行之前，Count = 最后一行之后）。
        /// 用已生成的容器实测位置，避免依赖行高常量。
        /// </summary>
        private int SliceInsertIndexAt(Point p)
        {
            int n = _sliceRows.Count;
            if (n == 0) return 0;

            for (int i = 0; i < n; i++)
            {
                var c = LstSlices.ItemContainerGenerator.ContainerFromIndex(i) as ListBoxItem;
                if (c == null || c.ActualHeight <= 0) continue;

                Point top = c.TranslatePoint(new Point(0, 0), SliceDropLayer);
                if (p.Y < top.Y + c.ActualHeight / 2) return i;
            }
            return n;
        }

        private void ShowSliceDropIndicator(int insert)
        {
            int n = _sliceRows.Count;
            if (n == 0) { HideSliceDropIndicator(); return; }

            double x = 2;
            double w = Math.Max(0, LstSlices.ActualWidth - 4);
            double y;

            if (insert >= n)
            {
                var last = LstSlices.ItemContainerGenerator.ContainerFromIndex(n - 1) as ListBoxItem;
                if (last == null || last.ActualHeight <= 0) { HideSliceDropIndicator(); return; }
                y = last.TranslatePoint(new Point(0, last.ActualHeight), SliceDropLayer).Y;
            }
            else
            {
                var first = LstSlices.ItemContainerGenerator.ContainerFromIndex(insert) as ListBoxItem;
                if (first == null || first.ActualHeight <= 0) { HideSliceDropIndicator(); return; }
                y = first.TranslatePoint(new Point(0, 0), SliceDropLayer).Y;
            }

            if (y < 0) y = 0;
            if (y > SliceDropLayer.ActualHeight) y = SliceDropLayer.ActualHeight;
            if (LstSlices.ActualWidth > 0)
                x = LstSlices.TranslatePoint(new Point(0, 0), SliceDropLayer).X + 2;

            Canvas.SetLeft(SliceDropIndicator, x);
            Canvas.SetTop(SliceDropIndicator, y - 1);
            SliceDropIndicator.Width = w;
            SliceDropIndicator.Visibility = Visibility.Visible;
        }

        private void HideSliceDropIndicator()
        {
            SliceDropIndicator.Visibility = Visibility.Collapsed;
        }

        /// <summary>把第 from 行整块搬到第 to 行，然后按新顺序重写扁平截点串</summary>
        private void MoveSliceRow(int from, int to)
        {
            if (from == to) return;

            List<string> flat = AppCore.MoveSliceBlock(_core.SlicePoints, from, to);
            if (flat.Count != _core.SlicePoints.Count) return;
            if (flat.SequenceEqual(_core.SlicePoints)) return;   // 没变（下标越界等）：不发这次通知

            _core.ReplaceSlicePoints(flat);

            // 列表重建后把选中与视图拉回被搬动的那一行，免得跳回顶部
            LstSlices.SelectedIndex = to;
            var c = LstSlices.ItemContainerGenerator.ContainerFromIndex(to) as ListBoxItem;
            if (c != null) c.BringIntoView();
        }

        /// <summary>「切片并合并」和「单独切片」共用的前置校验</summary>
        private bool TryGetSliceRequest(out List<string> points, out string input, out string output)
        {
            points = _core.SlicePoints.ToList();
            input = null;
            output = null;

            if (points.Count == 0 || points.Count % 2 != 0)
            {
                MessageBox.Show("截点不符规范（需要成对出现）", "警告", MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }

            if (_compress == null)
            {
                MessageBox.Show("请先在「压缩裁剪」页载入文件", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }

            input = _compress.InputPath;
            output = _compress.OutputPath;

            // 旧版 MergeSliceVideo / SplitSliceVideo 只校验「截点个数为偶数」，对输入**不做**文件存在性检查
            // （直接用 textBox1.Text 拼命令）。这里曾多加了 File.Exists(input) —— 会把 URL 输入挡掉，
            // 已移除；仅保留"确实没有输入/目标"这一层结构性兜底。
            if (string.IsNullOrEmpty(input) || string.IsNullOrEmpty(output))
            {
                MessageBox.Show("请先在「压缩裁剪」页载入文件并指定目标文件", "提示",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                return false;
            }
            return true;
        }

        private void OnMergeSlices(object sender, RoutedEventArgs e)
        {
            List<string> points; string input, output;
            if (!TryGetSliceRequest(out points, out input, out output)) return;

            _core.CurrentState = "切片并合并";

            if (_core.FastCutEnabled)
            {
                Task.Run(() => _core.MergeSliceVideo(points, input, output, dto => _core.ConvertCmd(dto)));
            }
            else
            {
                var snapshot = points;
                Task.Run(() =>
                {
                    string cmd = _core.BuildSliceMergeOldCommand(snapshot, input, output);
                    _core.ConvertVideo(cmd);
                });
            }
        }

        /// <summary>单独切片：每段各自存一个文件到目标文件所在目录，不做合并</summary>
        private void OnSplitSlices(object sender, RoutedEventArgs e)
        {
            List<string> points; string input, output;
            if (!TryGetSliceRequest(out points, out input, out output)) return;

            _core.CurrentState = "单独切片";

            // 旧版「单条 filter_complex」本质是边切边拼，产不出独立片段，
            // 所以这里统一走逐段管线（CutOneSegment），与合并版的行为保持一致。
            Task.Run(() =>
            {
                var made = _core.SplitSliceVideo(points, input, output, dto => _core.ConvertCmd(dto));
                if (made.Count == 0) return;

                string folder = Path.GetDirectoryName(output) ?? "";
                string sample = Path.GetFileName(made[0]);
                string msg = "已生成 " + made.Count + " 个片段：\n" + folder + "\n\n" +
                             "命名从 " + sample + " 起顺延。";
                Dispatcher.BeginInvoke(new Action(() =>
                    MessageBox.Show(this, msg, "单独切片完成", MessageBoxButton.OK, MessageBoxImage.Information)));
            });
        }

        protected override void OnClosed(EventArgs e)
        {
            _core.Probe.AbortAllDetect();
            base.OnClosed(e);
        }
    }
}
