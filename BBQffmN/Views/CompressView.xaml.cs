using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Ffm.Controls;
using Ffm.Models;
using Ffm.Services;
using Microsoft.Win32;

namespace Ffm.Views
{
    public partial class CompressView : UserControl
    {
        private readonly AppCore _core = AppCore.Instance;
        private bool _suppress;
        /// <summary>控件初始化完成前不要回写注册表（ComboBox 装载子项时会触发一次 SelectionChanged）</summary>
        private bool _ready;

        /// <summary>当前是不是极简模式（R84：「一键截点」只在普通模式出现）</summary>
        private bool _compactMode;

        // 「已经为哪个文件、按哪个档位把吸附点算出来了」。
        // 用处有二：① 档位被自动恢复时 OnLoaded 那一刻还没有视频，算不了 ——
        // 要靠它判断「这个文件还没算过」，好在 OnVideoLoaded 里补一次；
        // ② 「带文件启动」时 OnLoaded 与 OnVideoLoaded 会先后各来一次，
        // 靠它去掉后面那次（否则会白起一个立刻被掐掉的 ffprobe 进程）。
        private string _snapDonePath;
        private int _snapDoneMode = -1;
        /// <summary>OnVideoLoaded 是否已经把时长/游标/缩放应用过一次。切回标签时不要重放，否则会把用户调整过的游标重置</summary>
        private bool _videoUiApplied;

        /// <summary>
        /// 「截点 +」成功添加一个截点后触发。
        /// 极简模式下右侧截点卡默认是隐藏的（对齐旧版 button18_Click：点了截点才把列表露出来），
        /// 由 MainWindow 订阅此事件把截点卡显示出来。普通模式下 MainWindow 忽略即可。
        /// </summary>
        public event Action SlicePointAdded;

        /// <summary>
        /// 换文件 / 手动清空截点后触发。对齐旧版 Form1.redundancy.cs 的 Reset()：
        /// 换成别的视频时截点列表重新隐藏，等下一次点「截点 +」再露出来。
        /// </summary>
        public event Action SlicePointsCleared;

        /// <summary>载入期间「全画幅裁剪」是探测刚设的默认值，别拿它覆盖存档里的裁剪区</summary>
        private bool _cropRestorePending;

        /// <summary>
        /// 画质档位下拉的数据源（R92）。「自定义」不在表里，只有用户手改数字后才临时加进来 ——
        /// 所以平时它就是 5 项，符合「默认 / 极高 / 高 / 中 / 低」的约定。
        /// </summary>
        private readonly ObservableCollection<QualityProfile> _qualityItems = new ObservableCollection<QualityProfile>();

        // 按住连续缩放
        private readonly DispatcherTimer _zoomTimer;
        private int _zoomDir;   // +1 放大 / -1 缩小

        // 按住连续逐帧微调
        private readonly DispatcherTimer _frameTimer;
        private int _frameDir;      // +1 向后 / -1 向前
        private bool _syncingTarget;

        /// <summary>
        /// 把「已缓存区段」刷到时间轴上的定时器（R71）。
        /// 后台铺缓存时区段是**一点一点长出来的**，靠事件推太碎（每帧一次），
        /// 这里 700ms 拉一次；AppCore 会给一个指纹，没变化就什么都不做。
        /// </summary>
        private readonly DispatcherTimer _cacheMapTimer;

        public CompressView()
        {
            InitializeComponent();

            CmbRotation.ItemsSource = new List<Option>
            {
                new Option("无", -1),
                new Option("逆时针旋转 90° 后再水平翻转", 0),
                new Option("顺时针旋转 90°", 1),
                new Option("逆时针旋转 90°", 2),
                new Option("顺时针旋转 90° 后再水平翻转", 3),
                new Option("水平翻转", 4),
                new Option("垂直翻转", 5),
                new Option("旋转 180°", 7)
            };
            CmbRotation.SelectedIndex = 0;

            // R92：画质档位 / 输出编码两个下拉（之前编码在「配置 → 常规」，按用户要求搬到本行）
            foreach (var q in QualityCatalog.Levels) _qualityItems.Add(q);
            CmbQuality.ItemsSource = _qualityItems;
            CmbEncoder.ItemsSource = EncoderCatalog.All;

            _zoomTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(90) };
            _zoomTimer.Tick += OnZoomTick;

            _frameTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
            _frameTimer.Tick += OnFrameTick;

            _cacheMapTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            _cacheMapTimer.Tick += OnCacheMapTick;

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;

            // 快捷键在页面级别兜底：时间轴只在自己有键盘焦点时才收得到
            PreviewKeyDown += OnViewKeyDown;
            // R81：松键才补精确帧（按住期间走旧方案，否则每步一次帧精确 seek 会把闸门占死）
            PreviewKeyUp += OnViewKeyUp;
            // 改键后刷新时间轴 tooltip / 说明文案
            Hotkeys.Changed += OnHotkeysChanged;
        }

        // ════════════════ 生命周期 ════════════════

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            _core.VideoLoaded += OnVideoLoaded;
            _core.PreviewSettingsApplied += OnPreviewSettingsApplied;
            _core.SnapPointsReady += OnSnapPointsReady;
            _core.SnapInfoChanged += OnSnapInfoChanged;
            _core.CropChanged += OnCropChanged;
            _core.ProgressChanged += OnProgressChanged;
            Timeline.ActiveThumbChanged += OnTimelineActiveThumb;
            Timeline.HoverMoved += OnTimelineHover;
            Timeline.InteractionEnded += OnTimelineInteractionEnded;

            // 恢复上次的吸附选项 —— 只有勾了「记住拖拽吸附选项」才恢复；
            // 没勾选就按「新文件默认关吸附」回到 0（换视频时也会重置，见 SetInputFile）。
            int snap = _core.RememberSnap ? ReadSnapModeSaved() : 0;
            _suppress = true;
            CmbSnap.SelectedIndex = snap;
            // R92：编码 / 码率系数从 core 回灌控件 —— 配置页也可以改这两项，
            // 若不回灌，下面 SyncOptionsToCore 会拿 XAML 里写死的 -1 覆盖掉刚设好的档位值
            CmbEncoder.SelectedValue = _core.VideoEncoder;
            NumCrf.Value = _core.Crf;
            _suppress = false;
            ApplySnapMode(snap);

            SyncOptionsToCore();
            UpdateCropTexts();
            SyncQualityUi();
            // R102·2：输出档位下拉在「还没载入文件」时也要有内容 —— 之前只在 OnVideoLoaded
            // 里重建，于是「画质页分析完 → 一键填入 → 第一次进压缩页」看到的是一只空下拉：
            // 填进去的 1080p 没地方显示（用户实测就是这个）。
            RebuildScaleOptions();

            _ready = true;

            UpdateHotkeyTexts();
            UpdateFrameUi();

            // R75：OnUnloaded 把缓存区段定时器停了，必须在这里重启 ——
            // 原来只有 OnVideoLoaded 会 Start，于是「去过一趟配置页再回来」之后拖拽条的
            // 深色缓存区段就永远不再刷新（悬浮/拖动照样写缓存，只是条上看不见）。
            // 顺手立刻刷一拍，回来那一下就是最新的。
            _cacheMapTimer.Start();
            OnCacheMapTick(null, EventArgs.Empty);

            // 切回标签时**不要**重放 OnVideoLoaded——那会把游标 Value1/Value2 重置回 [0, 最大]。
            // 只有当 VideoLoaded 事件发生在 Loaded 之前（启动早期 --open 载入早于页面挂载）才补放一次。
            if (!string.IsNullOrEmpty(_core.InputPath) && !_videoUiApplied)
                OnVideoLoaded(_core.InputPath, _core.DurationMs, _core.VideoWidth, _core.VideoHeight);
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            _core.VideoLoaded -= OnVideoLoaded;
            _core.PreviewSettingsApplied -= OnPreviewSettingsApplied;
            _core.SnapPointsReady -= OnSnapPointsReady;
            _core.SnapInfoChanged -= OnSnapInfoChanged;
            _core.CropChanged -= OnCropChanged;
            _core.ProgressChanged -= OnProgressChanged;
            Timeline.ActiveThumbChanged -= OnTimelineActiveThumb;
            Timeline.HoverMoved -= OnTimelineHover;
            Timeline.InteractionEnded -= OnTimelineInteractionEnded;
            Hotkeys.Changed -= OnHotkeysChanged;
            StopZoom();
            StopFrameStep();
            _cacheMapTimer.Stop();
        }

        /// <summary>
        /// 时间轴上「已缓存区段」的定时刷新（700ms 一次，指纹没变就跳过）。
        /// </summary>
        private void OnCacheMapTick(object sender, EventArgs e)
        {
            int fp;
            var ranges = _core.PreviewCachedRanges(out fp);
            Timeline.SetCachedRanges(ranges, fp);
            // R76：同一拍顺手刷新右下角缓存百分比 —— 空闲内存覆盖会随悬浮/拖动慢慢涨，
            // 没人定时来问就永远不变（内部去重，百分比没动不发事件）。
            _core.RefreshCacheProgress();
        }

        /// <summary>
        /// 预览设置刚应用完（R74）：不等 700ms 那一拍，立刻把「已缓存区段」重拉一次 ——
        /// 改「内存区间」等滑块回到压缩页时，深色区段马上就是最新的。
        /// 事件可能从非 UI 线程抛来（后台线程调 ApplyPreviewSettings），转回 UI 线程。
        /// </summary>
        private void OnPreviewSettingsApplied()
        {
            if (!Dispatcher.CheckAccess())
            {
                Dispatcher.BeginInvoke(new Action(OnPreviewSettingsApplied));
                return;
            }
            OnCacheMapTick(null, EventArgs.Empty);
        }

        // ════════════════ 文件载入 ════════════════

        /// <summary>
        /// 整页的拖放（R87：从「每个框各挂一对」收成**页面一份**）。
        /// <para>
        /// 必须走 Preview 系列（隧道路由，从根往下走）：TextBox 基类 <c>AllowDrop</c> 默认 true，
        /// 会把**文件**拖放先吃掉、判成不可放置并 <c>Handled=true</c>，冒泡阶段的 <c>Drop</c>
        /// 永远等不到。隧道阶段根节点先拿到事件，拦下就不再有「哪个框吃掉了」的区别 ——
        /// 「处理文件 / 目标文件」两个框因此行为完全一致（拖入 = 载入该文件）。
        /// </para>
        /// <para>
        /// 只拦文件：拖**文本**进来时原样放行，交给 TextBox 自己粘（路径框要能用）。
        /// </para>
        /// </summary>
        private void OnDragOver(object sender, DragEventArgs e)
        {
            FileDropHelper.PreviewDragOver(e);
        }

        private void OnDrop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            var files = (string[])e.Data.GetData(DataFormats.FileDrop);
            if (files == null || files.Length == 0) return;
            SetInputFile(files[0]);
            e.Handled = true;
        }

        /// <summary>预览策略降级时在提示行写一句（由主窗口转发，见 MainWindow.ShowPreviewStrategy）。</summary>
        public void ShowPreviewStrategyHint(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            LblHint.Text = text;
        }

        /// <summary>
        /// 换回普通视频时把那一句收掉。只清「我们自己写的那句」—— 提示行还要承载别的消息，
        /// 无条件清空会把用户正在看的提示一起抹掉。
        /// </summary>
        public void ClearPreviewStrategyHint()
        {
            if (LblHint.Text != null && LblHint.Text.StartsWith("该视频较大", StringComparison.Ordinal))
                LblHint.Text = "";
        }

        // ════════════════ 「处理文件」输入框（可手填路径 / URL）════════════════

        private void OnBrowseInput(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "选择要处理的文件",
                Filter = "媒体文件|*.mp4;*.3gp;*.avi;*.flv;*.mov;*.rmvb;*.wmv;*.mpg;*.mpeg;*.rm;*.ram;*.swf;*.gif;*.ts;*.m3u8;*.bmp;*.jpg;*.jpeg;*.png;*.webp|所有文件|*.*"
            };
            if (dlg.ShowDialog() == true) SetInputFile(dlg.FileName);
        }

        /// <summary>
        /// 「载入播放器中正在播放的视频」小图标。
        /// 直接读播放器进程**当前打开着**的视频文件（句柄枚举，与「无痕 / 清播放记录」无关），
        /// 找不到才退回到 24 小时内动过的「最近使用记录」。挑出确实存在的视频文件填进「处理文件」
        /// 并照常走探测；都没有就只在提示行说一声，不弹任何框。
        /// </summary>
        private void OnLoadLastOpened(object sender, RoutedEventArgs e)
        {
            LastOpenedVideo.Result hit;
            try { hit = LastOpenedVideo.Find(); } catch { hit = null; }

            if (hit == null)
            {
                LblHint.Text = "未找到播放器正在播放的视频";
                _core.AppendLog("载入最近视频：没有正在播放的播放器，最近使用记录里也没有可用的视频文件");
                return;
            }

            _core.AppendLog("载入最近视频（" + hit.Source + "）：" + hit.Path);
            SetInputFile(hit.Path);
        }

        /// <summary>
        /// 「同步播放器进度到起点游标」小图标。
        /// 从系统媒体控件（SMTC）读播放器此刻的播放位置，取到「起点时间」上：
        /// 起点时间框 + 时间轴 1 号游标 + 预览图一起跟着走，等于替用户把「播放器里找到的那个点」
        /// 手工抄进程序这一步省掉。
        ///
        /// · 只读到为止：不改播放器的播放/暂停/进度，不弹任何框。
        /// · 优先挑「标题 = 当前载入文件」的那个会话（多个播放器开着时不会串台）。
        /// · 没载入视频 / 没有播放器接入 / 读不到位置 —— 都只在提示行说一声就返回。
        /// </summary>
        private void OnSyncFromPlayer(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_core.InputPath) || _core.DurationMs <= 0)
            {
                LblHint.Text = "先载入一个视频，再同步播放器进度";
                return;
            }

            BtnSyncPlayer.IsEnabled = false;
            string currentPath = _core.InputPath;

            // SMTC 是异步接口，Query() 会阻塞 —— 扔到后台线程，读完再回 UI 线程
            Task.Run(() =>
            {
                List<MediaSessionService.Info> all;
                try { all = MediaSessionService.Query(); } catch { all = null; }

                MediaSessionService.Info hit = null;
                try { hit = MediaSessionService.Pick(all, currentPath); } catch { }

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    BtnSyncPlayer.IsEnabled = true;
                    ApplyPlayerPosition(hit, all);
                }), DispatcherPriority.Normal);
            });
        }

        /// <summary>把读到的播放器位置应用起点游标（UI 线程）。</summary>
        private void ApplyPlayerPosition(MediaSessionService.Info hit, List<MediaSessionService.Info> all)
        {
            if (hit == null)
            {
                LblHint.Text = (all == null || all.Count == 0)
                    ? "没读到播放器进度（播放器需正在播放，且已接入系统媒体控件）"
                    : "没读到播放器进度（多个播放器时按文件名匹配）";
                _core.AppendLog("同步播放器进度：没有可用的会话"
                    + (all != null && all.Count > 0 ? "（当前有 " + all.Count + " 个）" : ""));
                return;
            }

            double max = _core.DurationMs > 0 ? _core.DurationMs : FileHelper.MaxTimeTextMs;
            double ms = hit.PositionMs;
            if (ms < 0) ms = 0;
            if (ms > max) ms = max;

            // 与 CommitTime 同一条路径：静默写游标，再统一刷新时间框 / 时间范围 / 预览
            _suppress = true;
            Timeline.Value1 = ms;
            _suppress = false;

            TxtTime1.Text = FileHelper.MsToTimeText(ms);
            _core.SetTimeRange(TxtTime1.Text, TxtTime2.Text);
            _core.RequestPreview(ms);

            LblHint.Text = "已同步 " + hit.AppName + " 的进度：" + FileHelper.MsToTimeText(ms);
            _core.AppendLog("同步播放器进度（" + hit.AppName
                + (string.IsNullOrEmpty(hit.Title) ? "" : " / " + hit.Title) + "）："
                + FileHelper.MsToTimeText(ms));
        }

        private void OnInputKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            CommitInputText();
            e.Handled = true;
        }

        private void OnInputCommit(object sender, RoutedEventArgs e)
        {
            CommitInputText();
        }

        /// <summary>
        /// 提交手填的「处理文件」。与旧版一致 —— 输入框里写什么就用什么，
        /// 所以本地文件与 URL / 网络流（交给 ffmpeg 直接拉取）都接受。
        /// </summary>
        private void CommitInputText()
        {
            string text = TxtInput.Text == null ? "" : TxtInput.Text.Trim();
            if (text.Length == 0) return;
            if (string.Equals(text, _core.InputPath, StringComparison.OrdinalIgnoreCase)) return;

            if (File.Exists(text))
            {
                SetInputFile(text);
                return;
            }

            // 非本地文件（URL、m3u8 网络流）：
            // 旧版 textBox1 手填时**不会**联动 textBox2（只有拖入文件 / 改序号才重算目标名），
            // 所以这里不碰目标框，原样保留；能否预览由探测结果决定。
            LblHint.Text = "";
            _core.LoadVideoAsync(text);
        }

        private void OnBrowseOutput(object sender, RoutedEventArgs e)
        {
            var dlg = new SaveFileDialog
            {
                Title = "选择目标文件",
                FileName = string.IsNullOrEmpty(TxtOutput.Text) ? "output.mp4" : Path.GetFileName(TxtOutput.Text),
                Filter = "MP4 视频|*.mp4|所有文件|*.*"
            };
            if (dlg.ShowDialog() == true) TxtOutput.Text = dlg.FileName;
        }

        /// <summary>
        /// 极简模式：把这一页整体压到旧版 WinForms 的档位（输入框 25 / 按钮 29 / 行距 6），
        /// 并关掉页面滚动 —— 要求是「挤在里面、绝不出滚动条」。
        ///
        /// 普通模式不做任何覆盖：所有尺寸回到全局样式（Card 的 14,12 内边距、30 高控件），
        /// 所以关掉极简模式后这一页与重构后的其它页面完全一致。
        /// </summary>
        public void ApplyCompactMode(bool on)
        {
            // R84：「一键截点」只在普通模式出现（用户要求极简不需要）。记下模式，
            // 档位切换时也要按它判断，否则极简下调一次吸附选项按钮又会冒出来。
            _compactMode = on;
            UpdateCutsToSlicesVisibility(CmbSnap.SelectedIndex);

            // ① 根滚动条：横向**一律**禁用（R47 用户裁定「窗口保持不变、压内容让它适配」）——
            //     窗口尺寸是用户锁定的基准（普通 1144 / 极简 651），内容必须自己挤进视口：
            //     横向禁用 = 有限宽测量，卡片宽恒等于滚动视口，过长文案由 TextTrimming 收成省略号，
            //     绝不出现横向滚动条（否则它会再挤压高度、连带出纵向滚动条）。
            //     ⚠ 这两行必须与 XAML 的默认值一致，且**与模式无关**：若写成 on ? ... : Auto，
            //     从极简切回普通时会把 XAML 的 Disabled/Stretch 覆盖回 Auto/Left → 问题复现。
            //     纵向则相反：极简禁用（418 高塞得下）、普通 Auto（内容长时可滚）。
            PageScroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            PageRoot.HorizontalAlignment = HorizontalAlignment.Stretch;
            PageScroll.VerticalScrollBarVisibility =
                on ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;

            // ② 卡片内边距 / 卡片间距
            //    极简：内边距与卡片间距都收到 2/2，给「418 高不出滚动条」腾出空间
            //    普通：顶部 21 是给「骑线标题」预留的（见 Themes/Controls.xaml 的 Card.Group）
            foreach (var card in new[] { CardFiles, CardParams, CardCrop, CardTime, CardOps })
            {
                card.Padding = on ? new Thickness(7, 2, 7, 2) : new Thickness(14, 21, 14, 12);
                card.Margin = on ? new Thickness(0, 0, 0, 2) : new Thickness(0, 0, 0, 12);
            }

            // ③ 骑在卡片边框上的小标题：极简下把负边距收一点、字号小一档
            //    极简 padding 顶只有 2，负边距 -4 正好把文字顶到上边框线上
            foreach (var cap in new[] { CapParams })
            {
                cap.FontSize = on ? 11 : 12.5;
                cap.Margin = on ? new Thickness(0, -4, 0, 3) : new Thickness(0, -30, 0, 10);
            }
            // 「文件」标题行整行（标题 + 载入图标）一起上移 —— 与「裁剪区域」标题行同款：
            // 标题自身不带边距，负边距挂在整行 Grid 上，图标跟着同一行跑到上边框线上。
            CapFiles.FontSize = on ? 11 : 12.5;
            CapFiles.Margin = new Thickness(0);
            RowCapFiles.Margin = on ? new Thickness(0, -4, 0, 3) : new Thickness(0, -30, 0, 10);
            BtnLastOpened.Width = on ? 16 : 18;
            BtnLastOpened.Height = on ? 16 : 18;
            // 「选择时间范围」标题行整行（标题 + 同步图标）—— 同上
            CapTime.FontSize = on ? 11 : 12.5;
            CapTime.Margin = new Thickness(0);
            RowCapTime.Margin = on ? new Thickness(0, -4, 0, 3) : new Thickness(0, -30, 0, 10);
            BtnSyncPlayer.Width = on ? 16 : 18;
            BtnSyncPlayer.Height = on ? 16 : 18;
            CapCrop.FontSize = on ? 11 : 12.5;
            CapCrop.Margin = new Thickness(0);
            // 「裁剪区域」标题行整行（标题 + 重置按钮）一起上移：普通 -27、极简 -4
            RowCapCrop.Margin = on ? new Thickness(0, -4, 0, 3) : new Thickness(0, -27, 0, 10);
            BtnResetCrop.Margin = new Thickness(0);
            BtnResetCrop.Height = on ? 20 : 24;
            BtnResetCrop.MinHeight = on ? 0 : 24;

            // ④ 输入类控件：TextBox / ComboBox / NumberBox 统一压到 25 高
            foreach (var tb in new[] { TxtInput, TxtOutput, TxtCropStart, TxtCropEnd,
                                       TxtCropSize, TxtTime1, TxtTime2 })
            {
                tb.Height = on ? 25 : double.NaN;
                tb.MinHeight = on ? 0 : 0;
                tb.FontSize = on ? 12 : (double)FindResource("FontSizeNormal");
                tb.Padding = on ? new Thickness(4, 0, 4, 0) : new Thickness(8, 5, 8, 5);
            }
            foreach (var cb in new[] { CmbRotation, CmbSnap, CmbQuality, CmbEncoder, CmbScale })
            {
                cb.Height = on ? 25 : double.NaN;
                cb.MinHeight = on ? 0 : 0;
                cb.FontSize = on ? 12 : (double)FindResource("FontSizeNormal");
                cb.Padding = on ? new Thickness(4, 0, 4, 0) : new Thickness(8, 5, 8, 5);
            }
            foreach (var nb in new[] { NumSuffix, NumCrf })
            {
                nb.Height = on ? 25 : double.NaN;
                nb.MinHeight = on ? 0 : 0;
            }
            // ④′c 浏览按钮（需求二·3）：极简模式下整只收掉 —— 输入框本身可直接键入路径，
            //       拖入文件也能载入，版面上不再需要这两个按钮。
            foreach (var b in new[] { BtnBrowseInput, BtnBrowseOutput })
                b.Visibility = on ? Visibility.Collapsed : Visibility.Visible;

            // ④′d R92：极简 651 宽塞不下四个参数（实测「输出参数」行会被挤到只剩箭头），
            //       画质与输出编码整组收掉 —— 它们在「配置管理 → 输出」里有一份完全同步的副本。
            foreach (var el in new FrameworkElement[] { LblQuality, CmbQuality, LblEncoder, CmbEncoder })
                el.Visibility = on ? Visibility.Collapsed : Visibility.Visible;

            // ⑤ 行间距
            foreach (var row in new[] { RowInput, RowRotation, RowCrop, RowTime, RowSnap })
                row.Margin = on ? new Thickness(0, 0, 0, 2) : new Thickness(0, 0, 0, 10);
            RowOutput.Margin = new Thickness(0);

            // ⑤″ 裁剪行 / 目标行里「第二个及以后」的字段标签（终点 / 宽高 / 序号后缀）：
            //     普通模式靠 12px 左边距拉开分组；极简下行宽紧张，收到 8px 把宽度让给输入框
            //     —— 否则终点框放不下 "320 , 240" 末尾会被裁掉。
            foreach (var lb in new[] { LblCropEnd, LblCropSize, LblScale })
                lb.Margin = on ? new Thickness(8, 0, 4, 0) : new Thickness(12, 0, 6, 0);
            LblSuffix.Margin = on ? new Thickness(8, 0, 4, 0) : new Thickness(10, 0, 6, 0);

            // ⑤‴ 输出档位（R102·3）和裁剪挤同一行：极简 651 宽只有 338 拿来放这一行，
            //      四组（起点 / 终点 / 宽高 / 输出）硬算下来三个框各剩 40 —— 连 "2160 , 3840"
            //      （73.3）都显示不全。既然放不下，就收**新增的那一组**（输出），
            //      把起点 / 终点 / 宽高 原样留住：这一行于是与「加缩放之前」逐像素一致。
            //      极简下画质 / 编码本来也收起（走配置页副本），输出档位同属参数类，一并收起。
            LblScale.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            CmbScale.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            // 尺寸提示两种模式都不占行内位置：普通模式整行只有 484 逻辑宽，
            // 它一占就是 44 —— 三个坐标框会被压到 66，而「2160 , 3840」要 73.3，末尾就截字。
            // 尺寸改由下拉自己的 ToolTip 说（UpdateScaleHint 里同步），信息没丢，位置省出来了。
            TxtScaleHint.Visibility = Visibility.Collapsed;

            // ⑤′ 游标微调行：极简下整行收掉（418 高装不下）。
            //      逐帧微调在时间轴上用 ←/→（Shift 每次 10 帧）与「1 帧」快捷键仍然可用，
            //      这里只是不在版面上占一整行，普通模式原样保留。
            RowFine.Visibility = on ? Visibility.Collapsed : Visibility.Visible;

            // ⑤‴ 操作卡里的状态提示「已添加截点 HH:MM:SS.mmm」：**新版独有**（旧版无此元素）。
            //      极简高度正好卡在 418，再多这一行就会把卡片挤破、文字只露半截；
            //      而且同样的信息截点列表里一目了然，所以极简下收掉，普通模式照旧。
            LblHint.Visibility = on ? Visibility.Collapsed : Visibility.Visible;

            // ⑥ 时间轴与缩放 / 微调按钮
            //    极简 42：容下「信息条 18 + 轨道 + 刻度文字 15」且刻度不压轨道
            Timeline.Height = on ? 42 : 72;
            Timeline.Margin = on ? new Thickness(0, 0, 0, 2) : new Thickness(0, 0, 0, 8);
            foreach (var b in new[] { BtnZoomOut, BtnZoomIn, BtnZoomFit, BtnZoomSel })
                b.Width = on ? 24 : 32;
            foreach (var b in new[] { BtnStepBack, BtnStepFwd })
                b.Width = on ? 44 : 56;

            // ⑦ 操作按钮行：压到旧版 29 高
            foreach (var b in new[] { BtnEdit, BtnMosaic, BtnSetCover, BtnClearCover,
                                      BtnSnapshot, BtnAddSlice })
            {
                b.MinHeight = on ? 26 : 30;
                b.Height = on ? 24 : double.NaN;
                b.FontSize = on ? 11 : (double)FindResource("FontSizeNormal");
                // 二·3：极简下把内边距也收一档，让「剪辑 … 截点 +」六个按钮回到同一行
                b.Padding = b == BtnEdit
                    ? new Thickness(9, 0, 9, 0)
                    : new Thickness(7, 0, 7, 0);
                b.Margin = on ? new Thickness(0, 0, 3, 0) : new Thickness(0, 0, 6, 6);
            }
        }

        /// <summary>设置处理文件并探测信息</summary>
        public void SetInputFile(string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;

            // R83：按文件后缀自动开/关「允许加载扩展名（本地 m3u8 专用）」——
            // 拖入 .m3u8 自动勾上（分片列表要 -allowed_extensions ALL 才读得进来），
            // 拖入其它文件自动取消（没理由一直给 ffmpeg 放开任意扩展名）。
            AutoM3u8For(path);

            bool switched = !string.Equals(TxtInput.Text, path, StringComparison.OrdinalIgnoreCase);

            // ── 换文件时按旧版 Reset() 清理状态 ──
            // 截点属于"上一部视频"，留着容易误切片；但直接清掉会丢用户刚标好的点，
            // 所以列表非空时先确认一次（首次载入列表为空，不会打扰）。
            if (switched && _core.SlicePoints.Count > 0)
            {
                var owner = Window.GetWindow(this);
                var r = owner != null
                    ? MessageBox.Show(owner,
                        "已切换到新文件。\r\n当前截点列表有 " + _core.SlicePoints.Count + " 个截点，是否清空？",
                        "切换文件", MessageBoxButton.YesNo, MessageBoxImage.Question)
                    : MessageBox.Show(
                        "已切换到新文件。\r\n当前截点列表有 " + _core.SlicePoints.Count + " 个截点，是否清空？",
                        "切换文件", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (r == MessageBoxResult.Yes)
                {
                    _core.ClearSlicePoints();
                    if (SlicePointsCleared != null) SlicePointsCleared();
                }
            }

            // 换文件：游标/时长 UI 需要重新应用
            _videoUiApplied = false;
            _cropRestorePending = true;   // 载入时不要拿"全画幅"覆盖存档里的裁剪区

            TxtInput.Text = path;
            LblHint.Text = "";

            _suppress = true;
            // 序号后缀复位为 -1（旧版 Reset() 会做，否则目标名会带上上一部视频的 _N）
            NumSuffix.Value = -1;
            SetAutoOutputPath(FileHelper.CoverPath(path, "_", true, _core.SuffixToMp4, _core.SuffixToJpg));
            _suppress = false;

            // 每换一个文件都回到「关闭吸附」，避免沿用上一部视频的吸附设置 ——
            // 除非在配置页勾了「记住拖拽吸附选项」，那样档位跨视频保持不变。
            if (!_core.RememberSnap) ResetSnapToOff();

            _core.LoadVideoAsync(path);
        }

        /// <summary>
        /// 按处理文件的后缀自动开/关「允许加载扩展名（本地 m3u8 专用）」（R83 用户要求）。
        /// <para>
        /// .m3u8 的分片列表里全是 .ts/.key 这类扩展名，不给 <c>-allowed_extensions ALL</c>
        /// ffmpeg 直接拒读；反之处理普通文件时留着它，等于无谓地放开任意扩展名。
        /// 配置页那个复选框读写的是 <c>CHECKBOX9</c>，这里写同一个键 → 配置页照常显示。
        /// </para>
        /// </summary>
        private void AutoM3u8For(string path)
        {
            bool m3u8 = FileHelper.IsM3u8Path(path);
            if (_core.M3u8Mode == m3u8) return;
            _core.M3u8Mode = m3u8;
            AppSettings.Set("CHECKBOX9", m3u8);
            // 🔴 m3u8 分支在 ConvertCmd 里固定 `-c copy`（R100），缩放滤镜根本进不了命令。
            //    与其让下拉停在一个「看着选中、其实不生效」的值上，不如退回「原始」——
            //    界面上说的必须和命令行里写的一致。（载入视频后 724 行会重建档位）
            if (m3u8 && _core.OutputShortSide > 0) _core.OutputShortSide = 0;
        }

        /// <summary>
        /// 读取存档里的吸附档位（0=关闭，1/2=关键帧，3/4=转场，5/6=关键帧+转场）。
        /// <para>
        /// 兼容旧工程只存了开关（CHECKBOX12）的机器 —— 旧工程 IniCache 里有同样的兜底，
        /// 迁移后若只认 SNAP_MODE，从老版本升上来的用户会丢掉"吸附已开启"这个状态。
        /// </para>
        /// </summary>
        private static int ReadSnapModeSaved()
        {
            object saved = AppSettings.Get("SNAP_MODE");
            if (saved != null)
            {
                int mode;
                if (int.TryParse(Convert.ToString(saved), out mode) && mode >= 0 && mode <= 6) return mode;
                return 0;
            }

            object legacy = AppSettings.Get("CHECKBOX12");
            if (legacy != null)
            {
                try { return Convert.ToBoolean(legacy) ? 1 : 0; }
                catch { }
            }
            return 0;
        }

        /// <summary>把吸附下拉框恢复到「关闭吸附」并落盘</summary>
        private void ResetSnapToOff()
        {
            _suppress = true;
            CmbSnap.SelectedIndex = 0;
            _suppress = false;

            ApplySnapMode(0);
            AppSettings.Set("SNAP_MODE", 0);
        }

        private void OnSuffixChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppress) return;
            UpdateOutputPath();
        }

        private void UpdateOutputPath()
        {
            string input = TxtInput.Text;
            if (string.IsNullOrEmpty(input)) return;

            double v = NumSuffix.Value;
            string add = "_";
            if (v != -1) add += v.ToString("0");

            SetAutoOutputPath(FileHelper.CoverPath(input, add, true, _core.SuffixToMp4, _core.SuffixToJpg));
        }

        /// <summary>
        /// 最近一次**自动生成**的目标路径（尚未套用配置页的「输出文件夹」）。
        /// <para>
        /// 目标框有三个写入点：载入视频、序号变化、另存为。前两个是程序算出来的，
        /// 配置一改就该跟着变；另存为 / 手打是用户的显式意图，不能被配置悄悄改掉 ——
        /// 所以只要 TextChanged 不是本类自己触发的，就把这份「原始路径」作废。
        /// </para>
        /// </summary>
        private string _naturalOutput = "";

        /// <summary>正在由本类写目标框（用来区分「程序改」和「用户改」）</summary>
        private bool _settingOutput;

        /// <summary>写目标框：记住未套用「输出文件夹」的原始路径，显示时按配置替换文件夹</summary>
        private void SetAutoOutputPath(string natural)
        {
            _naturalOutput = natural ?? "";

            _settingOutput = true;
            try
            {
                // R106：配置页「输出文件夹」勾选启用时，文件夹部分换成它、文件名不变；
                // 未启用时 ApplyOutputDir 原样返回，行为与旧版逐字节一致。
                TxtOutput.Text = FfmConfig.ApplyOutputDir(_naturalOutput);
            }
            finally
            {
                _settingOutput = false;
            }
        }

        /// <summary>
        /// 配置页改了「输出文件夹」（勾选 / 取消 / 改路径）后重算目标框。
        /// 手改过的目标框不抢（<see cref="_naturalOutput"/> 已作废时直接返回）。
        /// </summary>
        public void ReapplyOutputDir()
        {
            if (string.IsNullOrEmpty(_naturalOutput)) return;
            SetAutoOutputPath(_naturalOutput);
        }

        public string InputPath { get { return TxtInput.Text; } }
        public string OutputPath { get { return TxtOutput.Text; } }

        /// <summary>
        /// 目标路径回写到 <see cref="AppCore.OutputPath"/>（R93）。
        /// <para>
        /// 原来这个值只活在 TxtOutput.Text 里（<see cref="AppCore.OutputPath"/> 从没被赋过值），
        /// 画质评估页的「带入当前文件」要靠它拿成品路径 —— 不同步的话那边永远是空的。
        /// </para>
        /// </summary>
        private void OnOutputTextChanged(object sender, TextChangedEventArgs e)
        {
            // 不是本类自己写的 → 用户手打 / 另存为选了别处：这份「原始路径」作废，
            // 之后配置页再改「输出文件夹」也不会把用户选的位置顶掉。
            if (!_settingOutput) _naturalOutput = "";

            _core.OutputPath = TxtOutput.Text;
        }

        // ════════════════ 视频载入回调 ════════════════

        private void OnVideoLoaded(string path, double durationMs, int w, int h)
        {
            // 有视频后时间轴的悬浮预览图接管了悬停显示，自带的大段快捷键 ToolTip 会在
            // 悬停半秒后弹出来盖在预览图上 —— 载入后收掉（没载入时仍然保留教学提示）。
            Timeline.ToolTip = null;

            if (!string.Equals(path, TxtInput.Text, StringComparison.OrdinalIgnoreCase))
            {
                _suppress = true;
                TxtInput.Text = path;
                _suppress = false;
            }

            // 旧版没有「原始尺寸」这个控件，这里也不再显示；分辨率信息在右侧「媒体信息」卡里有。

            _suppress = true;
            Timeline.Minimum = 0;
            Timeline.Maximum = durationMs > 0 ? durationMs : 100;
            Timeline.Value1 = 0;
            Timeline.Value2 = durationMs > 0 ? durationMs : 100;
            // 旧版：textBox3 / textBox4（起点 / 终点时间）只在**拖入文件**时由 trackBar21 赋值，
            // 手工输入 URL / m3u8 这条路不会赋值 —— 一直是空字符串，ConvertCmd 里
            // `!"".Equals(beginTime)` 判空后就不加 -ss/-to，命令因此可以正常执行。
            // 这里必须同样按"有没有真的探测到时长为准"：探测不到（durationMs <= 0，本地 m3u8
            // 的远端分片拉不动就会这样）时**留空**，否则会拼出
            // `-ss 00:00:00.000 -to 00:00:00.000` 这种 0 长度区间，ffmpeg 必然失败。
            TxtTime1.Text = durationMs > 0 ? FileHelper.MsToTimeText(0) : "";
            TxtTime2.Text = durationMs > 0 ? FileHelper.MsToTimeText(durationMs) : "";
            _suppress = false;

            _core.SetTimeRange(TxtTime1.Text, TxtTime2.Text);
            Timeline.ZoomToFit();
            UpdateCropTexts();
            RebuildScaleOptions();   // R102：输出分辨率档位跟着源走

            // 已缓存区段：换片先把上一部的深色区段清掉，再立刻拉一次（别等 700ms 后那一拍）
            Timeline.SetCachedRanges(new List<long[]>(), 0);
            _cacheMapTimer.Start();
            OnCacheMapTick(null, EventArgs.Empty);

            // 同一文件再次载入时，把上次的裁剪区恢复回来（CROP_START 此前"只写不读"）
            RestoreCropForFile(path);
            _cropRestorePending = false;

            UpdateFrameUi();

            // ── 视频就绪 ⇒ 按当前档位把吸附点算出来（R58）──
            //
            // 这是「档位被记住了，但吸附不生效」的根因修复。档位若是**自动恢复**的
            // （配置页勾了「记住拖拽吸附选项」），设置它的是 OnLoaded，而那一刻
            // 还没有视频（无文件启动、切页回来都是这样）→ RefreshSnapPoints 立刻
            // 空手而归；之后载入视频时又没人再补一次 —— 于是下拉框明明显示着
            // 「关键帧」，拖游标却一点吸附都没有。
            // 换视频同理：档位没变，但手上那批吸附点是**上一部视频**的，必须重算。
            // （手动改档位这条路不受影响：OnSnapChanged 出发时视频早就有了。）
            int snapNow = CmbSnap.SelectedIndex;
            if (snapNow < 0) snapNow = 0;
            bool snapAlreadyDone = snapNow > 0 && snapNow == _snapDoneMode
                                   && string.Equals(_core.InputPath, _snapDonePath,
                                                    StringComparison.OrdinalIgnoreCase);
            if (!snapAlreadyDone)
            {
                // 先把上一部视频留下的点摘掉：新的要等探测（关键帧约 1 秒、转场十几秒），
                // 这段空窗里绝不能拿别人的关键帧去吸附。
                Timeline.SetSnapPoints(null);
                ApplySnapMode(snapNow);
            }

            // 标记 UI 已应用：切回标签时不要重放本函数（否则游标会被重置）
            _videoUiApplied = true;

            // 载入后把键盘焦点交给时间轴，← / → 可以立刻用（否则得先点一下时间轴）
            if (IsLoaded) Timeline.Focus();
        }

        private void UpdateCropTexts()
        {
            _suppress = true;
            TxtCropStart.Text = _core.CropStartX + " , " + _core.CropStartY;
            TxtCropEnd.Text = _core.CropEndX + " , " + _core.CropEndY;
            TxtCropSize.Text = _core.CropWidth + " , " + _core.CropHeight;
            _suppress = false;
            _core.SetCropEndText(TxtCropEnd.Text);
            _core.SetResolutionText(TxtCropSize.Text);
        }

        private void OnCropChanged()
        {
            UpdateCropTexts();

            // 载入探测刚设的"全画幅"默认值不算用户编辑，别写进存档
            if (_cropRestorePending) return;
            SaveCropForFile(TxtInput.Text);
        }

        // ════════════════ 输出分辨率（R102）════════════════

        /// <summary>缩放下拉项：Id = 目标**短边**像素（0 = 原始）</summary>
        private sealed class ScaleOption
        {
            public int Id { get; set; }
            public string Label { get; set; }
            public override string ToString() { return Label; }
        }

        /// <summary>
        /// 按当前源分辨率重建档位。只列比源小的 —— 放大只会变糊还白费码率，
        /// 所以 1080p 的源根本看不到 2160p 这一项。
        /// </summary>
        private void RebuildScaleOptions()
        {
            int sw = _core.VideoWidth, sh = _core.VideoHeight;
            int srcShort = Math.Min(sw, sh);
            int want = _core.OutputShortSide;

            var list = new List<ScaleOption>();
            list.Add(new ScaleOption { Id = 0, Label = "原始（不缩放）" });
            foreach (int side in new[] { 2160, 1440, 1080, 720, 480 })
            {
                // 🔴 源尺寸未知（还没载入文件 / 探测还没回来）时不能把已选档位丢掉：
                //    一键填入是「先写 core 再进页面」，这一刻 VideoWidth 可能是 0，
                //    照旧逻辑整张表只剩「原始」，`OutputShortSide` 随即被清成 0 ——
                //    表现就是「编码器/CRF 都填上了，输出还是原始」（R102·2 用户实测）。
                if (srcShort > 0) { if (side >= srcShort) continue; }
                else if (side != want) continue;
                // 尺寸不写进标签：右边 TxtScaleHint 已经显示「→ 宽×高」，
                // 标签里再写一遍就把下拉挤满。但 2160/1440 得带上业界叫法 ——
                // 用户嘴里说的是「压到 2K 还是 1080p」，程序里只写 1440p 对不上号。
                string alias = side == 2160 ? "（4K）" : side == 1440 ? "（2K）" : "";
                list.Add(new ScaleOption { Id = side, Label = side + "p" + alias });
            }

            _suppress = true;
            CmbScale.ItemsSource = list;
            CmbScale.SelectedValue = _core.OutputShortSide;
            if (CmbScale.SelectedIndex < 0) CmbScale.SelectedIndex = 0;
            _suppress = false;

            // 换了分辨率更小的片子时，原来选的档位可能已经不存在了 → 回落到「原始」
            var cur = CmbScale.SelectedItem as ScaleOption;
            _core.OutputShortSide = cur != null ? cur.Id : 0;
            UpdateScaleHint();
        }

        /// <summary>代码侧改了 OutputShortSide 之后回灌下拉（R102 一键填入用）。</summary>
        public void SyncScaleFromCore()
        {
            if (!IsLoaded) return;
            RebuildScaleOptions();
        }

        private void OnScaleChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppress) return;
            var o = CmbScale.SelectedItem as ScaleOption;
            _core.OutputShortSide = o != null ? o.Id : 0;
            UpdateScaleHint();
        }

        private void UpdateScaleHint()
        {
            var o = CmbScale.SelectedItem as ScaleOption;
            if (o == null || o.Id <= 0)
            {
                TxtScaleHint.Text = _core.VideoWidth > 0 ? "与源一致" : "";
                CmbScale.ToolTip = "输出分辨率 = 原始，不缩放。\n"
                                 + "把画面缩到指定「短边」（宽高里较小的那个）；比源还大的档位不会列出来 ——\n"
                                 + "放大只会变糊，还白费码率。缩放会重编码视频轨，不能与「流复制」同时用。";
                return;
            }
            int ow, oh;
            TargetSize(_core.VideoWidth, _core.VideoHeight, o.Id, out ow, out oh);
            // 不带「→」：这一行要和起点/终点/宽高共用，箭头白占十几像素
            TxtScaleHint.Text = ow + "×" + oh;
            // 🔴 行内不显示尺寸（见 ApplyCompactMode ⑤‴），改由下拉自己的 ToolTip 说
            CmbScale.ToolTip = "输出 " + ow + "×" + oh + "（短边 " + o.Id + "）。\n"
                             + "短边 = 宽高里较小的那个边；比源还大的档位不会列出来 ——\n"
                             + "放大只会变糊，还白费码率。缩放会重编码视频轨，不能与「流复制」同时用。";
        }

        /// <summary>按短边算目标宽高（保持比例，宽高取偶数给 yuv420p 用）。</summary>
        private static void TargetSize(int sw, int sh, int shortSide, out int ow, out int oh)
        {
            if (sw <= 0 || sh <= 0) { ow = oh = 0; return; }
            if (sw <= sh) { ow = shortSide; oh = Even(sh * (double)shortSide / sw); }
            else { ow = Even(sw * (double)shortSide / sh); oh = shortSide; }
        }

        private static int Even(double v)
        {
            int n = (int)Math.Round(v);
            return Math.Max(2, n / 2 * 2);
        }

        // ════════════════ 裁剪区记忆（按文件） ════════════════

        /// <summary>
        /// 裁剪区存档键：按文件路径的哈希生成，做到"每个文件的裁剪区各自记住"。
        /// 旧版没有这个能力；新版原来写了个全局 <c>CROP_START</c> 却从不读取（半成品），
        /// 这里改成按文件记忆并真正读回来，且不会因为换文件把别的文件的裁剪区覆盖掉。
        /// </summary>
        private static string CropKey(string path)
        {
            if (string.IsNullOrEmpty(path)) return null;

            using (var md5 = MD5.Create())
            {
                byte[] hash = md5.ComputeHash(Encoding.UTF8.GetBytes(path.ToLowerInvariant()));
                var sb = new StringBuilder("CROP_", 22);
                for (int i = 0; i < 8; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private void SaveCropForFile(string path)
        {
            string key = CropKey(path);
            if (key == null) return;

            AppSettings.Set(key, _core.CropStartX + "," + _core.CropStartY + "," +
                                _core.CropEndX + "," + _core.CropEndY);
        }

        private void RestoreCropForFile(string path)
        {
            string key = CropKey(path);
            if (key == null) return;

            var values = ParseCrop(AppSettings.GetString(key));
            if (values == null) return;

            _core.SetCrop(values[0], values[1], values[2], values[3]);
            UpdateCropTexts();
        }

        /// <summary>解析 "sx,sy,ex,ey"；不合法返回 null</summary>
        private static int[] ParseCrop(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;

            string[] parts = text.Split(',');
            if (parts.Length != 4) return null;

            var v = new int[4];
            for (int i = 0; i < 4; i++)
                if (!int.TryParse(parts[i].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v[i]))
                    return null;
            return v;
        }

        // ════════════════ 时间轴 ════════════════

        private void OnTimelineValue1(object sender, EventArgs e)
        {
            if (_suppress) return;
            _suppress = true;
            string t = FileHelper.MsToTimeText(Timeline.Value1);
            TxtTime1.Text = t;
            _suppress = false;

            _core.SetTimeRange(TxtTime1.Text, TxtTime2.Text);
            RequestTimelinePreview(Timeline.Value1);
        }

        private void OnTimelineValue2(object sender, EventArgs e)
        {
            if (_suppress) return;
            _suppress = true;
            string t = FileHelper.MsToTimeText(Timeline.Value2);
            TxtTime2.Text = t;
            _suppress = false;

            _core.SetTimeRange(TxtTime1.Text, TxtTime2.Text);
            RequestTimelinePreview(Timeline.Value2);
        }

        private void OnTimelineViewChanged(object sender, EventArgs e)
        {
            // 视图缩放后预览与选区无关，这里只做轻量刷新，无需额外处理
        }

        private void OnTime1Commit(object sender, RoutedEventArgs e) { CommitTime(true); }
        private void OnTime2Commit(object sender, RoutedEventArgs e) { CommitTime(false); }

        private void OnTime1Key(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) { CommitTime(true); Keyboard.ClearFocus(); }
        }

        private void OnTime2Key(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) { CommitTime(false); Keyboard.ClearFocus(); }
        }

        private void CommitTime(bool isFirst)
        {
            TextBox box = isFirst ? TxtTime1 : TxtTime2;
            double ms;
            if (!FileHelper.TryParseTimeText(box.Text, out ms))
            {
                box.Text = FileHelper.MsToTimeText(isFirst ? Timeline.Value1 : Timeline.Value2);
                return;
            }

            _suppress = true;
            if (isFirst) Timeline.Value1 = ms;
            else Timeline.Value2 = ms;
            _suppress = false;

            _core.SetTimeRange(TxtTime1.Text, TxtTime2.Text);
            _core.RequestPreview(ms);
        }

        // ════════════════ 时间框滚轮调值 ════════════════
        //
        // 滚轮作用在「光标所在的那一段数字」上（时 / 分 / 秒 / 毫秒），每格 ±1 个单位：
        // 毫秒 1ms、秒 1s、分 1min、时 1h —— 越界自然进位（00:00:59.500 的秒段上滚 → 00:01:00.500），
        // 显示出的每一段恒为正常时间值；整体再夹到 [00:00:00.000, 视频时长]，与时间轴游标可达范围一致。
        // 换算本身在 FileHelper.StepTimeText（纯函数，自检可覆盖），这里只负责取光标位置。
        // 用 Preview 而不是冒泡的 MouseWheel：TextBox 模板里的 PART_ContentHost 是个
        // ScrollViewer（滚动条 Hidden），冒泡时它会先吃掉滚轮。
        // 命中数字段就提交（与手工输入同一条 CommitTime：写回时间轴 + 刷新预览），
        // 没命中就放行，滚轮仍旧滚页面。

        private void OnTimeWheel(object sender, MouseWheelEventArgs e)
        {
            TextBox box = sender as TextBox;
            if (box == null || e.Delta == 0 || string.IsNullOrEmpty(box.Text)) return;

            int caret = box.GetCharacterIndexFromPoint(e.GetPosition(box), true);
            double max = _core.DurationMs > 0 ? _core.DurationMs : FileHelper.MaxTimeTextMs;

            string next = FileHelper.StepTimeText(box.Text, caret, e.Delta > 0 ? 1 : -1, max);
            if (next == null) return;

            e.Handled = true;

            bool isFirst = ReferenceEquals(box, TxtTime1);
            box.Text = next;
            CommitTime(isFirst);
        }

        // ════════════════ 裁剪区坐标直输 ════════════════
        // 除了在预览图上框选/点击取点，起点与终点也允许直接敲精确坐标 ——
        // 取点万一还是不顺，用户至少有"打字"这条不会误触的退路。

        private void OnCropStartCommit(object sender, RoutedEventArgs e) { CommitCropCoord(true); }
        private void OnCropEndCommit(object sender, RoutedEventArgs e) { CommitCropCoord(false); }

        private void OnCropStartKey(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) { CommitCropCoord(true); Keyboard.ClearFocus(); }
        }

        private void OnCropEndKey(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) { CommitCropCoord(false); Keyboard.ClearFocus(); }
        }

        private void CommitCropCoord(bool isStart)
        {
            TextBox box = isStart ? TxtCropStart : TxtCropEnd;

            int x, y;
            if (!TryParseCoord(box.Text, out x, out y))
            {
                // 解析不了就把显示还原成当前真实值，不留半截脏文本
                box.Text = (isStart ? _core.CropStartX + " , " + _core.CropStartY
                                    : _core.CropEndX + " , " + _core.CropEndY);
                return;
            }

            // 走和取点完全相同的入口，保持"起点必须在终点左上"的不变量
            if (isStart) _core.SetCropStart(x, y);
            else _core.SetCropEnd(x, y);

            // SetCropStart/End 可能按不变量做夹取，回显实际生效值
            UpdateCropTexts();
        }

        /// <summary>解析 "X , Y" / "X,Y" / "X Y"（逗号、中文逗号、空格、制表符、分号、竖线都行）</summary>
        private static bool TryParseCoord(string text, out int x, out int y)
        {
            x = y = 0;
            if (string.IsNullOrWhiteSpace(text)) return false;

            string[] parts = text.Split(new[] { ',', '，', ';', '；', '|', ' ', '\t' },
                                        StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return false;

            if (!int.TryParse(parts[0].Trim(), out x)) return false;
            if (!int.TryParse(parts[1].Trim(), out y)) return false;

            return x >= 0 && y >= 0;
        }

        // ════════════════ 缩放 ════════════════

        private void OnZoomInDown(object sender, MouseButtonEventArgs e) { StartZoom(+1); }
        private void OnZoomOutDown(object sender, MouseButtonEventArgs e) { StartZoom(-1); }
        private void OnZoomUp(object sender, MouseButtonEventArgs e) { StopZoom(); }

        private void OnZoomLeave(object sender, MouseEventArgs e)
        {
            if ((Mouse.LeftButton & MouseButtonState.Pressed) != MouseButtonState.Pressed) StopZoom();
        }

        private void StartZoom(int dir)
        {
            _zoomDir = dir;
            ZoomStep();
            _zoomTimer.Start();
        }

        private void OnZoomTick(object sender, EventArgs e)
        {
            // 鼠标可能在按钮外松开，这里兜底
            if ((Mouse.LeftButton & MouseButtonState.Pressed) != MouseButtonState.Pressed)
            {
                StopZoom();
                return;
            }
            ZoomStep();
        }

        private void ZoomStep()
        {
            const double stepIn = 1.5;
            double factor = _zoomDir > 0 ? stepIn : 1.0 / stepIn;
            Timeline.ZoomBy(factor, Timeline.ViewCenter);
        }

        private void StopZoom()
        {
            _zoomTimer.Stop();
            _zoomDir = 0;
        }

        private void OnZoomFit(object sender, RoutedEventArgs e) { StopZoom(); Timeline.ZoomToFit(); }

        private void OnZoomSelection(object sender, RoutedEventArgs e) { StopZoom(); Timeline.ZoomToSelection(); }

        // ════════════════ 游标微调（逐帧） ════════════════

        /// <summary>按住后进入连续微调前的等待时间：太短会把"单击"误判成长按</summary>
        private const int FrameRepeatDelayMs = 400;

        /// <summary>本次按住期间是否已经由定时器重复过（避免松手时 Click 再补一步）</summary>
        private bool _stepRepeated;
        private int _stepArmedAt;

        /// <summary>把帧率信息同步到界面；没有帧率时禁用微调控件</summary>
        private void UpdateFrameUi()
        {
            double fd = _core.FrameDurationMs;
            bool ok = fd > 0;

            Timeline.FrameDurationMs = fd;

            if (ok)
            {
                // 文案要短：这一行是靠右的说明文字，太长会被卡片边缘切掉（配 TextTrimming 兜底）
                LblFrameInfo.Text = string.Format(CultureInfo.InvariantCulture,
                    "每帧 {0:0.###} ms · {1:0.###} fps · {2} 按吸附间隔跳", fd, _core.FrameRate,
                    Hotkeys.KeyText(Hotkeys.Get(HotkeyAction.JumpPrev)) + " / "
                    + Hotkeys.KeyText(Hotkeys.Get(HotkeyAction.JumpNext)));
            }
            else
            {
                LblFrameInfo.Text = string.Format(CultureInfo.InvariantCulture,
                    "每帧 —（未探测到帧率，{0} / {1} 微调不可用）",
                    Hotkeys.KeyText(Hotkeys.Get(HotkeyAction.PrevFrame)),
                    Hotkeys.KeyText(Hotkeys.Get(HotkeyAction.NextFrame)));
            }

            BtnStepBack.IsEnabled = ok;
            BtnStepFwd.IsEnabled = ok;

            // 目标游标的选择与帧率无关：PgUp / PgDn 只依赖吸附点，没有帧率也要能选
            bool hasVideo = _core.DurationMs > 0;
            SegThumb1.IsEnabled = hasVideo;
            SegThumb2.IsEnabled = hasVideo;
        }

        /// <summary>在时间轴上点了某个游标后，把左 / 右切换按钮同步过去</summary>
        private void OnTimelineActiveThumb(object sender, EventArgs e)
        {
            if (SegThumb1 == null || SegThumb2 == null) return;

            _syncingTarget = true;
            try
            {
                if (Timeline.ActiveThumb == 2) SegThumb2.IsChecked = true;
                else SegThumb1.IsChecked = true;
            }
            finally { _syncingTarget = false; }
        }

        // ════════════════ 悬浮预览（PotPlayer 式） ════════════════

        /// <summary>上一次向核心请求悬浮帧的时间（毫秒）；NaN = 没有。</summary>
        private double _hoverReqMs = double.NaN;
        /// <summary>浮窗上次落点（逻辑像素），用来避免每个 MouseMove 都去搬一次分层窗口。</summary>
        private double _hoverLastX = double.NaN;
        /// <summary>鼠标现在是否还悬在时间轴轨道上（取帧是异步的，回来时要确认这一点再显示）。</summary>
        private bool _hoverActive;
        /// <summary>上一次画进浮窗的那份 JPEG 字节：命中缓存时会反复回调同一份，没必要重复解码。</summary>
        private byte[] _hoverLastShown;

        /// <summary>
        /// 鼠标悬在时间轴轨道上移动 → 浮窗跟着走，显示悬浮位置的那一帧。
        /// <para>
        /// 这里只管「位置」与「要不要问一次」（很便宜）；真正昂贵的取帧由
        /// <c>AppCore.RequestHoverFrame</c> 负责 —— 缓存命中就同步回调，未命中交给 <c>HoverLoop</c>
        /// 按 100ms 节流抓（单线程顺序 ⇒ 任意时刻最多一个进程在飞）。**不再等鼠标停稳**：
        /// 那会让缓慢移动时一帧都不出（浮窗里时间标签在跳、画面却不动），
        /// 正是用户报的「悬浮比右侧预览卡很多」。
        /// </para>
        /// </summary>
        private void OnTimelineHover(object sender, DualThumbTimeline.TimelineHoverEventArgs e)
        {
            if (!e.Ms.HasValue || string.IsNullOrEmpty(_core.InputPath))
            {
                _hoverActive = false;
                HoverPop.IsOpen = false;
                _hoverReqMs = _hoverLastX = double.NaN;
                return;
            }

            _hoverActive = true;
            double ms = e.Ms.Value;

            // ① 位置浮窗（便宜，但要防止每个 MouseMove 都去 SetWindowPos 搬一次分层窗口）
            if (double.IsNaN(_hoverLastX) || Math.Abs(e.X - _hoverLastX) >= 2)
            {
                _hoverLastX = e.X;
                double imgH = 90;
                if (HoverImg.Source is BitmapSource bmp) imgH = 160.0 * bmp.PixelHeight / bmp.PixelWidth;
                HoverPop.HorizontalOffset = e.X - 80;
                HoverPop.VerticalOffset = -(imgH + 22);
            }
            if (HoverPop.IsOpen) HoverTime.Text = FileHelper.MsToTimeText(ms);

            // ② 取帧：位置挪够 6 像素才问一次（缓存命中会同步回调，所以来回扫过的区域照样跟手）
            if (double.IsNaN(_hoverReqMs) || Math.Abs(ms - _hoverReqMs) >= 6)
            {
                _hoverReqMs = ms;
                _core.RequestHoverFrame(ms, bytes =>
                {
                    var dc = Dispatcher;
                    if (!dc.CheckAccess()) { dc.BeginInvoke(new Action(() => ShowHoverFrame(bytes, ms))); return; }
                    ShowHoverFrame(bytes, ms);
                });
            }
        }

        /// <summary>把悬浮帧画进浮窗。可能来自后台线程（先 Dispatcher 转一手，见 OnTimelineHover）。</summary>
        private void ShowHoverFrame(byte[] bytes, double ms)
        {
            if (bytes == null || bytes.Length == 0) return;
            // 取帧是异步的：回来时鼠标可能已经离开时间轴了 —— 那就别再把它弹出来
            if (!_hoverActive) return;
            // 同一份缓存字节不重复解码（悬停在同一桶上时会被反复回调）—— 只更新时间标签。
            // ⚠️ 必须带上 IsOpen 判定：浮窗关上后重新移回来时，得走完整路径把它再打开。
            if (HoverPop.IsOpen && ReferenceEquals(bytes, _hoverLastShown))
            {
                HoverTime.Text = FileHelper.MsToTimeText(ms);
                return;
            }
            _hoverLastShown = bytes;
            HoverImg.Source = FFmpegService.DecodeFrame(bytes);
            HoverTime.Text = FileHelper.MsToTimeText(ms);
            HoverPop.IsOpen = true;
        }

        /// <summary>
        /// 游标拖拽结束（松手）→ 立刻去补抓游标所指那一帧的精确画面。
        /// 拖动途中一个抓帧进程都不起（值变化照旧走旧方案，命中桶就出图），松手才补精确帧。
        /// </summary>
        private void OnTimelineInteractionEnded(object sender, EventArgs e)
        {
            // 拖动过程不产生「逐帧待办」，先清掉按键残留，免得跟这次精确帧抢同一笔。
            Timeline.ClearPendingExact();
            _core.RequestRefineNow();
            _core.RequestPreviewExact(Timeline.ActiveThumb == 2 ? Timeline.Value2 : Timeline.Value1);
        }

        /// <summary>
        /// 游标时间变了 → 要预览帧。**一律走旧方案**（R81）。
        /// <para>
        /// R80 曾在这里把「逐帧微调」分流到精确帧，结果按住方向键时每一步都做一次帧精确
        /// seek（1440p 0.35~0.55s、4K 约 1s），ffmpeg 闸门被占死，悬浮 / 拖动帧全在排队，
        /// 手感发涩。现在按住期间回到旧方案（普通请求、命中桶就出图），精确帧只在
        /// **松手 / 松键**时补一次：拖动见 <see cref="OnTimelineInteractionEnded"/>，
        /// 键盘与「-1帧 / +1帧」见 <see cref="CommitPendingExact"/>。
        /// </para>
        /// </summary>
        private void RequestTimelinePreview(double ms)
        {
            _core.RequestPreview(ms);
        }

        /// <summary>
        /// 把时间轴上「按住期间留下的最后落点」补成精确帧（R81）。
        /// <para>
        /// 只在松手 / 松键时调用：普通请求会命中「同一桶里的旧帧」（桶宽 = 取样步长，
        /// 密度 10 帧/秒时 6 个视频帧共用一个桶），停下来后才需要那一帧真的是「这一刻」。
        /// 没有待办就什么都不做 —— 所以任何键松开都可以无脑调。
        /// </para>
        /// </summary>
        private void CommitPendingExact()
        {
            double ms = Timeline.TakePendingExactMs();
            if (ms < 0) return;
            _core.RequestPreviewExact(ms);
        }

        /// <summary>在时间轴上点了某个游标后…（见上）</summary>

        private void OnFineTargetChanged(object sender, RoutedEventArgs e)
        {
            // XAML 解析期 SegThumb1 的 IsChecked="True" 会先触发一次 Checked，
            // 那时排在它后面的 SegThumb2 还没被创建 —— 所以只能看 sender，不能读 SegThumb2.IsChecked。
            if (_syncingTarget || Timeline == null) return;

            if (ReferenceEquals(sender, SegThumb1)) Timeline.ActiveThumb = 1;
            else if (ReferenceEquals(sender, SegThumb2)) Timeline.ActiveThumb = 2;
        }

        // ── 单击一帧：交给 Click，键盘与 UIA 也能触发 ──

        private void OnStepClick(object sender, RoutedEventArgs e)
        {
            // 按住时已由定时器连续微调过，松手这里就不要再补一步
            if (_stepRepeated) { _stepRepeated = false; return; }

            _frameDir = ReferenceEquals(sender, BtnStepBack) ? -1 : +1;
            Timeline.ClearPendingExact();   // 只认这一次单击产生的落点，别把更早的残留补上来
            StepFrame();
            _frameDir = 0;
            // 单击就是「按一下松手」——补一次精确帧（按住连发由 OnStepUp 收尾时提交）
            CommitPendingExact();
        }

        // ── 按住连续微调 ──

        private void OnStepBackDown(object sender, MouseButtonEventArgs e) { ArmFrameStep(-1); }

        private void OnStepFwdDown(object sender, MouseButtonEventArgs e) { ArmFrameStep(+1); }

        private void OnStepUp(object sender, MouseButtonEventArgs e)
        {
            StopFrameStep();
            CommitPendingExact();       // 松手才补精确帧（R81）
        }

        private void OnStepLeave(object sender, MouseEventArgs e)
        {
            // 鼠标可能在按钮外松开，这里兜底停表
            if ((Mouse.LeftButton & MouseButtonState.Pressed) != MouseButtonState.Pressed)
            {
                StopFrameStep();
                CommitPendingExact();
            }
        }

        private void ArmFrameStep(int dir)
        {
            _frameDir = dir;
            _stepRepeated = false;
            _stepArmedAt = Environment.TickCount;
            _frameTimer.Start();
        }

        private void OnFrameTick(object sender, EventArgs e)
        {
            if ((Mouse.LeftButton & MouseButtonState.Pressed) != MouseButtonState.Pressed)
            {
                StopFrameStep();
                CommitPendingExact();   // 在按钮外松手也要补
                return;
            }

            // 先等一小段，避免把单击当成连按
            if (unchecked(Environment.TickCount - _stepArmedAt) < FrameRepeatDelayMs) return;

            _stepRepeated = true;
            StepFrame();
        }

        private void StopFrameStep()
        {
            _frameTimer.Stop();
            _frameDir = 0;
        }

        /// <summary>走一帧；按住 Shift 时一次走十帧。位移交给时间轴统一处理，预览会随之刷新。</summary>
        private void StepFrame()
        {
            if (_frameDir == 0 || !_core.CanStepFrame) return;

            int frames = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift ? 10 : 1;
            Timeline.StepFrames(Timeline.ActiveThumb == 2, _frameDir * frames);
        }

        /// <summary>
        /// 时间轴键盘操作，两种粒度：
        ///   ← / →        按帧微调（Shift 时一次 10 帧）
        ///   PageUp / PageDown  按当前选中吸附来源（关键帧 / 转场 / 两者）的间隔大跨度跳
        /// 时间轴自己有 OnKeyDown，但只有它拿到键盘焦点时才收得到；
        /// 点过「1帧」按钮或别的控件后焦点就跑了，主窗口还会再兜一层。
        /// </summary>
        private void OnViewKeyDown(object sender, KeyEventArgs e)
        {
            // 主窗口也在同一个隧道事件上兜底，先到先处理；不做这个判断，
            // 一次按键会被处理两遍（打点键会一次加两个截点）。
            if (e.Handled) return;
            if (HandleTimelineKey(e)) e.Handled = true;
        }

        /// <summary>松键 → 把按住期间累计的最后落点补成精确帧（R81，见 <see cref="CommitPendingExact"/>）。</summary>
        private void OnViewKeyUp(object sender, KeyEventArgs e)
        {
            CommitPendingExact();
        }

        /// <summary>改键后刷新与快捷键有关的提示文案</summary>
        private void OnHotkeysChanged()
        {
            UpdateHotkeyTexts();
            UpdateFrameUi();
        }

        /// <summary>把当前键位写进时间轴 tooltip 与「截点 +」按钮提示</summary>
        private void UpdateHotkeyTexts()
        {
            string step = Hotkeys.KeyText(Hotkeys.Get(HotkeyAction.PrevFrame))
                        + " / " + Hotkeys.KeyText(Hotkeys.Get(HotkeyAction.NextFrame));
            string jump = Hotkeys.KeyText(Hotkeys.Get(HotkeyAction.JumpPrev))
                        + " / " + Hotkeys.KeyText(Hotkeys.Get(HotkeyAction.JumpNext));
            string mark = Hotkeys.KeyText(Hotkeys.Get(HotkeyAction.AddSlice));

            if (TipStepKeys != null)
                TipStepKeys.Text = step + " = 按帧微调所选游标（Shift + " + step + " = 10 帧）";
            if (TipJumpKeys != null)
                TipJumpKeys.Text = jump + " = 按吸附间隔跨段跳（关键帧 / 转场，没有吸附点则约 1 秒）";
            if (TipMarkKeys != null)
                TipMarkKeys.Text = mark + " = 在当前位置记一个截点";

            if (BtnAddSlice != null)
                BtnAddSlice.ToolTip = "把当前起点时间加入右侧截点列表（快捷键 " + mark + "），成对后即可「切片并合并」";
        }

        /// <summary>
        /// 处理时间轴的按键。返回值表示是否消费了这次按键。
        /// 键位来自 Hotkeys（配置页可改），供本页 PreviewKeyDown 与主窗口的兜底处理共用
        /// （主窗口那条路能覆盖"焦点还没落进页面"的情况）。
        /// </summary>
        public bool HandleTimelineKey(KeyEventArgs e)
        {
            HotkeyAction action;
            if (!Hotkeys.Match(Hotkeys.Normalize(e), out action)) return false;

            // 文本框 / 数值框里这些键另有含义（挪插入符、翻行、打字），不能抢
            object focused = Keyboard.FocusedElement;
            if (focused is TextBox || focused is NumberBox) return false;

            if (action == HotkeyAction.AddSlice)
            {
                AddCurrentTimeAsSlicePoint();
                return true;
            }

            bool second = Timeline.ActiveThumb == 2;

            if (action == HotkeyAction.JumpPrev || action == HotkeyAction.JumpNext)
            {
                // 大跨度跳转不需要帧率——吸附点集才是依据
                Timeline.StepSnapPoint(second, action == HotkeyAction.JumpPrev ? -1 : +1);
                return true;   // 到边界也吃掉，免得页面被翻走
            }

            if (!_core.CanStepFrame) return false;

            int dir = action == HotkeyAction.PrevFrame ? -1 : +1;
            int frames = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift ? 10 : 1;
            Timeline.StepFrames(second, dir * frames);

            // 无论是否真的走动（可能已到边界）都吃掉按键，免得页面被滚走
            return true;
        }

        /// <summary>
        /// 松键收尾（R81，供主窗口的窗口级 PreviewKeyUp 兜底）。
        /// 只认「按住期间有没有留下待办」，不认键位 —— 任何键松开调一次都是安全的，
        /// 没有待办就什么都不做。按住期间走旧方案，松键才补这一帧精确画面。
        /// </summary>
        public void HandleTimelineKeyUp(KeyEventArgs e)
        {
            CommitPendingExact();
        }

        // ════════════════ 吸附 ════════════════

        private void OnSnapChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_ready || _suppress) return;
            int mode = CmbSnap.SelectedIndex;
            if (mode < 0) mode = 0;
            AppSettings.Set("SNAP_MODE", mode);
            ApplySnapMode(mode);
        }

        private void ApplySnapMode(int mode)
        {
            // 重新应用档位 ⇒ 之前登记的「已为某文件算过」作废（见 OnVideoLoaded）。
            _snapDonePath = null;
            _snapDoneMode = -1;

            if (mode == 0)
            {
                Timeline.SnapMode = SnapMode.Off;
                Timeline.SnapPointLabel = "";
                Timeline.SetSnapPoints(null);
            }
            else
            {
                Timeline.SnapMode = (mode % 2 == 1) ? SnapMode.Strict : SnapMode.NearKeyframe;
                Timeline.SnapPointLabel = AppCore.SnapSourceLabel(mode);
                Timeline.SnapPointColor = AppCore.SnapSourceColor(mode);
            }
            _core.RefreshSnapPoints(mode);

            // R84：只有「纯转场」档位（3/4）才给「一键截点」—— 关键帧那几档没有转场时间戳，
            // 「关键帧+转场」5/6 混着关键帧，按转场切会把关键帧也当切点，不合适。
            UpdateCutsToSlicesVisibility(mode);

            // 只有「真的能算」才登记：没有视频时 RefreshSnapPoints 会原地早退（推 null），
            // 那种情况不算数，好让 OnVideoLoaded 在视频就绪后再补一次。
            if (mode > 0 && !string.IsNullOrEmpty(_core.InputPath) && System.IO.File.Exists(_core.InputPath))
            {
                _snapDonePath = _core.InputPath;
                _snapDoneMode = mode;
            }
        }

        private void OnSnapPointsReady(IList<double> points) { Timeline.SetSnapPoints(points); }

        /// <summary>
        /// 「一键截点」按钮的可见性（R84）：**纯转场**档位（3/4）且非极简模式才出现。
        /// 关键帧档位没有转场时间戳；「关键帧+转场」5/6 混着关键帧，按转场切会把关键帧
        /// 也当成切点 —— 都不是用户要的「按转场分割」。
        /// </summary>
        private void UpdateCutsToSlicesVisibility(int mode)
        {
            bool pureSceneCut = AppCore.SnapUsesSceneCuts(mode) && !AppCore.SnapUsesKeyframes(mode);
            BtnCutsToSlices.Visibility = (!_compactMode && pureSceneCut)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        /// <summary>
        /// 「一键截点」（R84）：把转场时间戳一次性写成截点 —— 0 → 转场1 → 转场2 → …… → 片尾，
        /// 每段显式一对，随后「切片并合并 / 单独切片」就能把整片按转场切干净。
        /// <para>
        /// 选中「转场 · …」时 Tab 已经在后台解码全片做检测，这里只等它的结果
        /// （<see cref="AppCore.WaitSceneCuts"/>），**不另起一个 ffmpeg** 重复解码；
        /// 等待放在后台线程，界面不卡。检测结果按路径缓存，第二次点几乎立即完成。
        /// </para>
        /// </summary>
        private void OnCutsToSlices(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrEmpty(_core.InputPath) || _core.DurationMs <= 0)
            {
                LblHint.Text = "视频还没就绪，稍后再试";
                return;
            }

            BtnCutsToSlices.IsEnabled = false;
            LblHint.Text = "正在读取转场时间戳…";

            Task.Run(() =>
            {
                List<double> cuts = _core.WaitSceneCuts(180000);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    BtnCutsToSlices.IsEnabled = true;

                    if (cuts == null)
                    {
                        LblHint.Text = "转场检测超时，请稍后再点一次";
                        return;
                    }

                    int segs = _core.BuildSlicesFromSceneCuts(cuts);
                    if (segs > 0)
                    {
                        LblHint.Text = "已按转场生成 " + segs + " 段（" + (segs * 2) + " 个截点）";
                        if (SlicePointAdded != null) SlicePointAdded();
                    }
                    else
                    {
                        LblHint.Text = "未检测到转场，无法生成截点";
                    }
                }));
            });
        }

        private void OnSnapInfoChanged(string text) { LblSnapInfo.Text = text; }

        // ════════════════ 选项同步 ════════════════

        private void OnRotationChanged(object sender, SelectionChangedEventArgs e)
        {
            if (CmbRotation.SelectedItem == null) return;
            int v = Convert.ToInt32(((Option)CmbRotation.SelectedItem).Value);
            _core.Rotation = v;
            ApplyRotationUi(v);

            // 旋转 / 翻转会直接改变预览画面（抓帧时带同一个 -vf），立刻用当前时间点重抓一帧，
            // 免得用户以为"选了没反应"。
            if (_core.DurationMs > 0 && !string.IsNullOrEmpty(TxtTime1.Text))
                _core.RequestPreviewText(TxtTime1.Text);
        }

        /// <summary>旋转不为「无」时裁剪区域不可用，把三个框压暗并禁止输入</summary>
        private void ApplyRotationUi(int rotation)
        {
            bool cropEnabled = rotation == -1;
            TxtCropStart.Opacity = TxtCropEnd.Opacity = TxtCropSize.Opacity = cropEnabled ? 1.0 : 0.45;

            // 起点/终点现在可以手打坐标，旋转时裁剪不参与命令生成，得一并禁掉输入
            TxtCropStart.IsReadOnly = TxtCropEnd.IsReadOnly = !cropEnabled;
        }

        private void OnCrfChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (_suppress) return;
            // 🔴 XAML 解析期 NumCrf.Value="-1" 会先触发一次本回调，那会儿 CmbQuality 还没建出来
            //    （同 R73 的 Slider.Minimum Coerce 坑）。不拦就是 NRE → 模态框 → UIA 全瞎。
            if (CmbQuality == null) return;
            // R92：手改数字 → 反查档位（正好等于某档的值就认那一档，否则落到「自定义」）
            _core.SetCrf(e.NewValue);
            SyncQualityUi();
            PersistQuality();
        }

        /// <summary>
        /// 画质档位下拉（R92）。选了档位 = 把「固定码率系数」换成当前输出编码对应的值。
        /// 「编码默认」= -1 = 不拼参数。
        /// </summary>
        private void OnQualityChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppress || !_ready) return;
            string id = CmbQuality.SelectedValue as string;
            if (string.IsNullOrEmpty(id)) return;

            _core.SetQualityLevel(id);          // 内部会把 Crf 换成该档在当前编码族上的值
            PersistQuality();

            _suppress = true;
            try { NumCrf.Value = _core.Crf; } catch { }
            _suppress = false;
            SyncQualityUi();
        }

        /// <summary>
        /// 输出编码下拉（R92 从配置页搬来）。换编码时**档位不变、数值重算** ——
        /// 原来选「高画质」，H.264→H.265 时 CRF 从 23 变 28；留在 23 会白涨一截体积（x265 的 23 更接近极高画质）。
        /// 「自定义」档不动数字。
        /// </summary>
        private void OnEncoderChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppress || !_ready) return;
            string id = CmbEncoder.SelectedValue as string;
            if (string.IsNullOrEmpty(id)) return;

            _core.SetVideoEncoder(id);
            try { AppSettings.Set("VIDEO_ENCODER", _core.VideoEncoder); } catch { }

            _suppress = true;
            try { NumCrf.Value = _core.Crf; } catch { }
            _suppress = false;
            SyncQualityUi();
        }

        /// <summary>把「当前 core 的 Crf + 编码族」映射成下拉的选中项（必要时动态挂上「自定义」）</summary>
        private void SyncQualityUi()
        {
            if (CmbQuality == null || _qualityItems == null) return;   // XAML 解析期守卫
            var q = QualityCatalog.Match((int)Math.Round(_core.Crf), _core.OutputCodecFamily);

            _suppress = true;
            try
            {
                bool hasCustom = _qualityItems.Contains(QualityCatalog.Custom);
                if (q.IsCustom && !hasCustom) _qualityItems.Add(QualityCatalog.Custom);
                else if (!q.IsCustom && hasCustom) _qualityItems.Remove(QualityCatalog.Custom);
                CmbQuality.SelectedValue = q.Id;
            }
            finally { _suppress = false; }

            UpdateCrfLabel();
        }

        /// <summary>
        /// 「码率系数」标签：留 <c>-1</c>（编码默认）时把**实际生效的值**写在括号里。
        /// <para>
        /// 用户要求（R94）：光看到框里一个 <c>-1</c> 有歧义，不知道到底用了多少 ——
        /// 所以显示成「码率系数(23)」，含义是「-1 = 交给编码器，它实际会用 23」。
        /// 硬编（NVENC）没有 CRF / CQ 数值 → 显示「自动」。
        /// </para>
        /// </summary>
        private void UpdateCrfLabel()
        {
            if (LblCrf == null) return;
            string v = _core.Crf < 0 ? QualityCatalog.DefaultValueText(_core.Encoder) : "";
            LblCrf.Text = string.IsNullOrEmpty(v) ? "码率系数" : "码率系数(" + v + ")";
        }

        /// <summary>
        /// 配置页改了编码 / 画质后回灌本页控件（R92）。本页懒加载、只 new 一次，
        /// 不主动同步就会停在旧值（压缩页显示的编码和实际用的编码不一致）。
        /// </summary>
        public void SyncQualityFromCore()
        {
            _suppress = true;
            try
            {
                CmbEncoder.SelectedValue = _core.VideoEncoder;
                NumCrf.Value = _core.Crf;
            }
            catch { }
            _suppress = false;
            SyncQualityUi();
        }

        /// <summary>档位落盘（码率系数本身不存注册表，重启由档位还原，与旧版行为一致）</summary>
        private void PersistQuality()
        {
            try { AppSettings.Set("QUALITY_LEVEL", _core.QualityLevel); } catch { }
        }

        /// <summary>
        /// 把本页两个参数回写到 AppCore。切标签回来时 OnLoaded 会重跑一次，
        /// 所以必须**从控件当前状态回读**：写死默认值会把用户选好的旋转悄悄清掉，
        /// 生成的 ffmpeg 命令里就丢了 <c>-vf transpose=N</c>（旧工程是每次构建命令时
        /// 直接读 comboBox1，不存在这个问题）。
        /// </summary>
        private void SyncOptionsToCore()
        {
            var opt = CmbRotation.SelectedItem as Option;
            int rotation = opt != null ? Convert.ToInt32(opt.Value) : -1;

            _core.Rotation = rotation;
            ApplyRotationUi(rotation);
            _core.SetCrf(NumCrf.Value);   // R92：顺带把档位反查出来（两者必须始终一致）
        }

        private void OnProgressChanged(int value, string percent, string detail) { }

        // ════════════════ 操作 ════════════════

        // 旧版没有「输入必须已存在」这一层校验：button1_Click 直接 EditVideo(textBox1.Text, textBox2.Text)，
        // 输入框里写 URL / 网络流 / m3u8 也照原样喂给 ffmpeg（button5/6/7/8 同理，只调用 ExistsFile()）。
        // 新版曾在这里加过 File.Exists(输入) 判断 —— 会把 URL 直接挡掉并弹「请先载入处理文件」，属于多做的限制，
        // 已移除；改由 AppCore.EditVideo 自身的 `string.IsNullOrEmpty(path1)` 兜底（只记日志、不弹窗）。

        /// <summary>目标文件已存在时提示并自动递增序号 —— 对应旧版 ExistsFile()</summary>
        private bool OutputExists()
        {
            // R106：真正要写文件之前，确保目标目录存在（只在本功能启用时才需要 ——
            // 默认路径永远在源文件所在目录，天然存在）。
            EnsureOutputFolder(TxtOutput.Text);

            if (File.Exists(TxtOutput.Text))
            {
                MessageBox.Show("目标路径存在文件", "警告", MessageBoxButton.OK, MessageBoxImage.Information);
                NumSuffix.Value = NumSuffix.Value + 1;
                UpdateOutputPath();
                return true;
            }
            return false;
        }

        /// <summary>
        /// 目标目录不存在时建出来（R106）。
        /// <para>
        /// 放在**真正要写文件之前**（<see cref="OutputExists"/> 是所有写入操作的统一入口），
        /// 而不是放在「算路径」那一步：配置页每敲一个字都会重算路径，顺手
        /// <c>CreateDirectory</c> 会在 "E:"、"E:\成" 这种中间态上满地建垃圾目录。
        /// ffmpeg 自己不会建目录，目录不在就直接 "Error opening output file"。
        /// </para>
        /// </summary>
        private static void EnsureOutputFolder(string file)
        {
            if (!FfmConfig.OutputDirActive) return;
            try
            {
                string dir = Path.GetDirectoryName(file);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);
            }
            catch { }
        }

        /// <summary>剪辑任务是否正在跑（true 时「剪辑」按钮就是「中断」）</summary>
        private bool _editing;

        private void OnEdit(object sender, RoutedEventArgs e)
        {
            // R99：任务进行中，这个按钮变成「中断」——再点一下就终止正在编码的 ffmpeg。
            if (_editing)
            {
                _core.CancelJob();
                BtnEdit.IsEnabled = false;        // 文字不变，避免按钮宽度跳动
                LblHint.Text = "正在中断…";
                return;
            }

            if (OutputExists()) return;

            string input = TxtInput.Text, output = TxtOutput.Text;
            _core.CurrentState = "剪辑";
            LblHint.Text = "正在剪辑…";

            _editing = true;
            BtnEdit.Content = "中断";
            BtnEdit.ToolTip = "点一下中断当前剪辑（正在编码的 ffmpeg 会被终止，源文件不会动）";
            _core.BeginJob();

            Task.Run(() =>
            {
                string hint;
                try
                {
                    _core.EditVideo(input, output, false);
                    hint = _core.LastJobCancelled
                        ? "剪辑已中断，源文件保留"
                        : "剪辑完成（耗时见日志）";
                }
                catch (Exception ex)
                {
                    hint = _core.LastJobCancelled ? "剪辑已中断，源文件保留" : "剪辑失败：" + ex.Message;
                }
                _core.EndJob();

                Dispatcher.BeginInvoke(new Action(() =>
                {
                    _editing = false;
                    BtnEdit.IsEnabled = true;
                    BtnEdit.Content = "剪辑";
                    BtnEdit.ToolTip = "按当前参数开始压缩 / 裁剪";
                    LblHint.Text = hint;
                }));
            });
        }

        private void OnMosaic(object sender, RoutedEventArgs e)
        {
            if (OutputExists()) return;

            if (_core.CropWidth <= 0 || _core.CropHeight <= 0)
            {
                MessageBox.Show("请先在预览图上选取马赛克区域", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            // 选区等于整幅 = 整部片子打马赛克，等于把片子毁了（旧版走 delogo 时甚至直接报错退出）。
            // 这种情况一定是"忘了框选"，拦下来比默默跑完更省事。
            if (_core.VideoWidth > 0 && _core.VideoHeight > 0
                && _core.CropStartX <= 0 && _core.CropStartY <= 0
                && _core.CropWidth >= _core.VideoWidth && _core.CropHeight >= _core.VideoHeight)
            {
                MessageBox.Show("当前选区是整幅画面，请先在预览图上框选要打马赛克的区域",
                                "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            _core.CurrentState = "加马赛克";
            string cmd = _core.BuildMosaicCommand(TxtOutput.Text);

            bool delayed = _core.DelayedExecute;
            _core.ConvertVideo(cmd);

            // 延迟执行时这里只入队，文件还不存在 —— 不能报"已提交"就完事，
            // 要说清"进了队列、等执行"，否则用户会以为已经处理好了。
            if (delayed)
                LblHint.Text = _core.IsQueueRunning
                    ? "马赛克已加入队列，队列正在自动执行"
                    : "马赛克已加入队列，去「任务队列」点「开始执行」";
            else
                LblHint.Text = File.Exists(TxtOutput.Text) ? "马赛克处理完成" : "马赛克处理失败，详见日志";

            _core.DeleteSourceWithSetting(TxtInput.Text);
        }

        private void OnSetCover(object sender, RoutedEventArgs e)
        {
            if (OutputExists()) return;

            string input = TxtInput.Text, output = TxtOutput.Text, frameTime = TxtTime1.Text;
            _core.CurrentState = "设置封面";
            LblHint.Text = "正在生成封面…";

            Task.Run(() =>
            {
                _core.SetCover(frameTime, output);
                _core.DeleteSourceWithSetting(input);
                Dispatcher.BeginInvoke(new Action(() => LblHint.Text = "封面设置完成"));
            });
        }

        private void OnClearCover(object sender, RoutedEventArgs e)
        {
            if (OutputExists()) return;

            _core.CurrentState = "清除封面";
            string cmd = "-i \"" + TxtInput.Text + "\" -c copy \"" + TxtOutput.Text + "\" ";
            _core.ConvertVideo(cmd);
            _core.DeleteSourceWithSetting(TxtInput.Text);
            LblHint.Text = "封面已清除";
        }

        private void OnSnapshot(object sender, RoutedEventArgs e)
        {
            // 旧版 button8_Click 没有任何前置校验，直接 GetPicBase(textBox3.Text, textBox1.Text + guid)
            _core.CurrentState = "截图";
            string target = TxtInput.Text + Guid.NewGuid().ToString("N");
            string timeText = TxtTime1.Text;
            LblHint.Text = "正在截图…";

            Task.Run(() =>
            {
                _core.CaptureToFile(timeText, target);
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    LblHint.Text = "截图完成：" + target + ".jpg";
                    _core.ReportProgress(100, "100%", "");
                }));
            });
        }

        private void OnAddSlicePoint(object sender, RoutedEventArgs e) { AddCurrentTimeAsSlicePoint(); }

        /// <summary>把当前起点时间加入截点列表（「截点 +」按钮与快捷键 I 共用）</summary>
        private void AddCurrentTimeAsSlicePoint()
        {
            if (string.IsNullOrEmpty(TxtTime1.Text)) return;
            _core.AddSlicePoint(TxtTime1.Text);
            LblHint.Text = "已添加截点 " + TxtTime1.Text;
            // 极简模式下由 MainWindow 负责把右侧截点卡显示出来（旧版点截点后会显示列表并加宽窗口）
            if (SlicePointAdded != null) SlicePointAdded();
        }

        private void OnResetCrop(object sender, RoutedEventArgs e)
        {
            _core.ResetCrop();
            UpdateCropTexts();
            SaveCropForFile(TxtInput.Text);
        }
    }
}
