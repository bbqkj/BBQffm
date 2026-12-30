using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Ffm.Services;

namespace Ffm.Controls
{
    /// <summary>关键帧吸附模式</summary>
    public enum SnapMode
    {
        /// <summary>关闭吸附，游标可停在任意位置</summary>
        Off = 0,

        /// <summary>严格量化：游标只能停留在吸附点位上</summary>
        Strict = 1,

        /// <summary>靠近才吸附：游标可自由拖动，靠近吸附点附近才被吸住</summary>
        NearKeyframe = 2
    }

    /// <summary>
    /// 双头时间轴（TrackBar2 的 WPF 重写版）。
    /// 支持：双游标区间选择、关键帧/转场吸附、视图缩放与平移、精调与临时绕过吸附。
    /// 值单位统一为毫秒。
    /// </summary>
    public class DualThumbTimeline : FrameworkElement
    {
        private enum Interaction
        {
            None,
            DragThumb1,
            DragThumb2,
            Pan
        }

        // ════════════════ 布局常量 ════════════════
        private const double InfoStripHeight = 18;
        private const double TrackHeight = 6;
        private const double ThumbWidth = 14;
        private const double ThumbHeight = 22;
        private const double TickLen = 5;
        private const double LabelHeight = 15;
        private const double SidePad = 30;

        // ════════════════ 状态 ════════════════
        private Interaction _mode = Interaction.None;

        private double _viewMin;
        private double _viewMax = 100;
        private bool _viewValid;

        private double _pxPerUnit;
        private double _leftPx;
        private double _rightPx;

        private double? _stuckPoint;
        private double _dragRaw;
        /// <summary>悬浮预览浮窗当前是否在显示（避免每条 MouseMove 都重复报「收起」）。</summary>
        private bool _hoverShown;
        /// <summary>本次交互拖的是游标（不是平移视图）—— 决定松手时要不要让宿主补抓精确帧。</summary>
        private bool _thumbDragged;
        private bool _lastBypass;
        private bool _hoverThumb1;
        private bool _hoverThumb2;

        /// <summary>微调目标游标：1 = 起点（左），2 = 终点（右）</summary>
        private int _activeThumb = 1;

        private Point _lastMouse;

        private readonly Typeface _typeface =
            new Typeface(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

        private readonly Typeface _typefaceBold =
            new Typeface(new FontFamily("Microsoft YaHei UI, Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal);

        // ════════════════ 依赖属性 ════════════════

        public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(
            nameof(Minimum), typeof(double), typeof(DualThumbTimeline),
            new FrameworkPropertyMetadata(0d, OnRangeChanged));

        public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(
            nameof(Maximum), typeof(double), typeof(DualThumbTimeline),
            new FrameworkPropertyMetadata(100d, OnRangeChanged));

        public static readonly DependencyProperty Value1Property = DependencyProperty.Register(
            nameof(Value1), typeof(double), typeof(DualThumbTimeline),
            new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnValue1Changed, CoerceValue1));

        public static readonly DependencyProperty Value2Property = DependencyProperty.Register(
            nameof(Value2), typeof(double), typeof(DualThumbTimeline),
            new FrameworkPropertyMetadata(100d, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnValue2Changed, CoerceValue2));

        public static readonly DependencyProperty SnapModeProperty = DependencyProperty.Register(
            nameof(SnapMode), typeof(SnapMode), typeof(DualThumbTimeline),
            new FrameworkPropertyMetadata(SnapMode.Off, OnVisualChanged));

        public static readonly DependencyProperty SnapPointColorProperty = DependencyProperty.Register(
            nameof(SnapPointColor), typeof(Color), typeof(DualThumbTimeline),
            new FrameworkPropertyMetadata(Ffm.AppCore.SnapKeyframeColor, OnVisualChanged));

        /// <summary>
        /// 布局方向。默认横向；垂直模式把时间轴自顶向下铺（对应旧工程 TrackBar2.Orientation）。
        /// </summary>
        public static readonly DependencyProperty OrientationProperty = DependencyProperty.Register(
            nameof(Orientation), typeof(Orientation), typeof(DualThumbTimeline),
            new FrameworkPropertyMetadata(Orientation.Horizontal, OnVisualChanged));

        public static readonly DependencyProperty SnapPointLabelProperty = DependencyProperty.Register(
            nameof(SnapPointLabel), typeof(string), typeof(DualThumbTimeline),
            new FrameworkPropertyMetadata("关键帧", OnVisualChanged));

        public static readonly DependencyProperty SnapCapturePxProperty = DependencyProperty.Register(
            nameof(SnapCapturePx), typeof(double), typeof(DualThumbTimeline), new PropertyMetadata(10d));

        public static readonly DependencyProperty SnapReleasePxProperty = DependencyProperty.Register(
            nameof(SnapReleasePx), typeof(double), typeof(DualThumbTimeline), new PropertyMetadata(14d));

        public static readonly DependencyProperty FineDragFactorProperty = DependencyProperty.Register(
            nameof(FineDragFactor), typeof(double), typeof(DualThumbTimeline), new PropertyMetadata(0.2d));

        public static readonly DependencyProperty ShowSnapPointsProperty = DependencyProperty.Register(
            nameof(ShowSnapPoints), typeof(bool), typeof(DualThumbTimeline),
            new FrameworkPropertyMetadata(true, OnVisualChanged));

        public static readonly DependencyProperty MaxZoomFactorProperty = DependencyProperty.Register(
            nameof(MaxZoomFactor), typeof(double), typeof(DualThumbTimeline), new PropertyMetadata(1000d));

        public static readonly DependencyProperty WheelZoomStepProperty = DependencyProperty.Register(
            nameof(WheelZoomStep), typeof(double), typeof(DualThumbTimeline), new PropertyMetadata(1.3d));

        // ── 外观 ──
        public static readonly DependencyProperty TrackColorProperty = DependencyProperty.Register(
            nameof(TrackColor), typeof(Color), typeof(DualThumbTimeline),
            new FrameworkPropertyMetadata(Color.FromRgb(0x2C, 0x34, 0x44), OnVisualChanged));

        public static readonly DependencyProperty SelectTrackColorProperty = DependencyProperty.Register(
            nameof(SelectTrackColor), typeof(Color), typeof(DualThumbTimeline),
            new FrameworkPropertyMetadata(Color.FromRgb(0x4D, 0x8D, 0xFF), OnVisualChanged));

        public static readonly DependencyProperty ThumbColor1Property = DependencyProperty.Register(
            nameof(ThumbColor1), typeof(Color), typeof(DualThumbTimeline),
            new FrameworkPropertyMetadata(Color.FromRgb(0x4D, 0x8D, 0xFF), OnVisualChanged));

        public static readonly DependencyProperty ThumbColor2Property = DependencyProperty.Register(
            nameof(ThumbColor2), typeof(Color), typeof(DualThumbTimeline),
            new FrameworkPropertyMetadata(Color.FromRgb(0x8B, 0x5C, 0xF6), OnVisualChanged));

        public static readonly DependencyProperty ThumbHoverColorProperty = DependencyProperty.Register(
            nameof(ThumbHoverColor), typeof(Color), typeof(DualThumbTimeline),
            new FrameworkPropertyMetadata(Color.FromRgb(0xFF, 0xFF, 0xFF), OnVisualChanged));

        public static readonly DependencyProperty TickColorProperty = DependencyProperty.Register(
            nameof(TickColor), typeof(Color), typeof(DualThumbTimeline),
            new FrameworkPropertyMetadata(Color.FromRgb(0x3A, 0x42, 0x52), OnVisualChanged));

        public static readonly DependencyProperty LabelColorProperty = DependencyProperty.Register(
            nameof(LabelColor), typeof(Color), typeof(DualThumbTimeline),
            new FrameworkPropertyMetadata(Color.FromRgb(0x98, 0xA2, 0xB3), OnVisualChanged));

        public static readonly DependencyProperty InfoColorProperty = DependencyProperty.Register(
            nameof(InfoColor), typeof(Color), typeof(DualThumbTimeline),
            new FrameworkPropertyMetadata(Color.FromRgb(0x6B, 0x74, 0x84), OnVisualChanged));

        // ── 逐帧微调 ──
        /// <summary>单帧时长（毫秒）。0 = 未知，此时方向键与微调按钮不生效</summary>
        public static readonly DependencyProperty FrameDurationMsProperty = DependencyProperty.Register(
            nameof(FrameDurationMs), typeof(double), typeof(DualThumbTimeline),
            new FrameworkPropertyMetadata(0.0));

        // ════════════════ 事件 ════════════════

        public event EventHandler Value1Changed;
        public event EventHandler Value2Changed;
        public event EventHandler ValueChanged;

        /// <summary>微调目标游标变化（1 = 起点 / 2 = 终点），供界面上的左右切换按钮同步</summary>
        public event EventHandler ActiveThumbChanged;

        /// <summary>
        /// 鼠标悬浮在时间轴上移动（非拖拽游标、非平移时）。
        /// <see cref="TimelineHoverEventArgs.Ms"/> = 悬浮位置的时间（毫秒，已钳到 [Minimum,Maximum]）；
        /// 为 null 表示离开 / 开始拖拽，宿主应收起悬浮预览浮窗。<see cref="TimelineHoverEventArgs.X"/> 是控件内逻辑横坐标。
        /// </summary>
        public event EventHandler<TimelineHoverEventArgs> HoverMoved;

        /// <summary>
        /// 游标拖拽结束（鼠标松开 / 丢掉捕获）。宿主借此立刻去补抓「游标所指那一帧」的精确画面 ——
        /// 拖动途中一个进程都不起，一松手就知道可以抓了，不必再等一段"停稳超时"。
        /// 只在**拖游标**时抛（点空白处平移视图不算，那时游标没动）。
        /// </summary>
        public event EventHandler InteractionEnded;

        /// <summary>
        /// 逐帧微调 / 吸附跳转之后「还没交出去」的落点（毫秒；-1 = 没有待办）。
        /// <para>
        /// R81：精确帧**不再每走一步就抓**。按住方向键会以自动重复（约 30ms 一次）连发，
        /// 每一步都做一次帧精确 seek（1440p 0.35~0.55s、4K 约 1s）等于把 ffmpeg 闸门占死，
        /// 同一时刻的悬浮 / 拖动帧只能排队 —— 手感就发涩（用户报的「悬浮变卡」）。
        /// 所以按住期间只记账（值变化照旧走普通请求、命中桶就出图 = 旧方案），
        /// 由宿主在**松手 / 松键**时调 <see cref="TakePendingExactMs"/> 取一次精确帧。
        /// </para>
        /// </summary>
        private double _pendingExactMs = -1;

        /// <summary>取走「待补的精确帧」落点并清空（没有待办返回 -1）。</summary>
        public double TakePendingExactMs()
        {
            double ms = _pendingExactMs;
            _pendingExactMs = -1;
            return ms;
        }

        /// <summary>丢掉待补的精确帧（换视频 / 切页 / 拖动开始时用）。</summary>
        public void ClearPendingExact() { _pendingExactMs = -1; }

        /// <summary><see cref="HoverMoved"/> 的事件参数。</summary>
        public class TimelineHoverEventArgs : EventArgs
        {
            /// <summary>悬浮位置的时间（毫秒）；null = 离开 / 开始拖拽，收起浮窗。</summary>
            public double? Ms { get; internal set; }
            /// <summary>鼠标在控件内的逻辑横坐标（浮窗跟随用）。</summary>
            public double X { get; internal set; }
        }

        // ════════════════ 属性访问器 ════════════════

        public double Minimum
        {
            get { return (double)GetValue(MinimumProperty); }
            set { SetValue(MinimumProperty, value); }
        }

        public double Maximum
        {
            get { return (double)GetValue(MaximumProperty); }
            set { SetValue(MaximumProperty, value); }
        }

        public double Value1
        {
            get { return (double)GetValue(Value1Property); }
            set { SetValue(Value1Property, value); }
        }

        public double Value2
        {
            get { return (double)GetValue(Value2Property); }
            set { SetValue(Value2Property, value); }
        }

        /// <summary>单帧时长（毫秒）；0 表示未知，逐帧微调不可用</summary>
        public double FrameDurationMs
        {
            get { return (double)GetValue(FrameDurationMsProperty); }
            set { SetValue(FrameDurationMsProperty, value); }
        }

        /// <summary>逐帧微调是否可用</summary>
        public bool CanStepFrame { get { return FrameDurationMs > 0; } }

        /// <summary>当前微调目标游标：1 = 起点（左），2 = 终点（右）</summary>
        public int ActiveThumb
        {
            get { return _activeThumb; }
            set
            {
                int v = value == 2 ? 2 : 1;
                if (_activeThumb == v) return;
                _activeThumb = v;
                InvalidateVisual();
                ActiveThumbChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        public SnapMode SnapMode
        {
            get { return (SnapMode)GetValue(SnapModeProperty); }
            set { SetValue(SnapModeProperty, value); }
        }

        public Color SnapPointColor
        {
            get { return (Color)GetValue(SnapPointColorProperty); }
            set { SetValue(SnapPointColorProperty, value); }
        }

        /// <summary>布局方向：横向（默认）/ 纵向</summary>
        public Orientation Orientation
        {
            get { return (Orientation)GetValue(OrientationProperty); }
            set { SetValue(OrientationProperty, value); }
        }

        public string SnapPointLabel
        {
            get { return (string)GetValue(SnapPointLabelProperty); }
            set { SetValue(SnapPointLabelProperty, value); }
        }

        public double SnapCapturePx
        {
            get { return (double)GetValue(SnapCapturePxProperty); }
            set { SetValue(SnapCapturePxProperty, value); }
        }

        public double SnapReleasePx
        {
            get { return (double)GetValue(SnapReleasePxProperty); }
            set { SetValue(SnapReleasePxProperty, value); }
        }

        public double FineDragFactor
        {
            get { return (double)GetValue(FineDragFactorProperty); }
            set { SetValue(FineDragFactorProperty, value); }
        }

        public bool ShowSnapPoints
        {
            get { return (bool)GetValue(ShowSnapPointsProperty); }
            set { SetValue(ShowSnapPointsProperty, value); }
        }

        public double MaxZoomFactor
        {
            get { return (double)GetValue(MaxZoomFactorProperty); }
            set { SetValue(MaxZoomFactorProperty, value); }
        }

        public double WheelZoomStep
        {
            get { return (double)GetValue(WheelZoomStepProperty); }
            set { SetValue(WheelZoomStepProperty, value); }
        }

        public Color TrackColor
        {
            get { return (Color)GetValue(TrackColorProperty); }
            set { SetValue(TrackColorProperty, value); }
        }

        public Color SelectTrackColor
        {
            get { return (Color)GetValue(SelectTrackColorProperty); }
            set { SetValue(SelectTrackColorProperty, value); }
        }

        // ── 已缓存区段（R71）────────────────────────────────────────────────
        //
        // 「轨道上哪些时间段已经有预览帧」——拖动条上把有缓存的区段画成**深色**，
        // 用户一眼就能看出「拖到这里会立刻出图 / 这里还要等后台解」。
        // 数据由宿主（CompressView）定时从 AppCore 取，一次给一批 [startMs, endMs) 半开区间。
        // 不用依赖属性：这里只需要「换了一批就重画」，走 SetCachedRanges 的指纹判断最省。
        private IList<long[]> _cachedRanges;
        private int _cachedFingerprint = int.MinValue;

        /// <summary>
        /// 更新「已缓存区段」并把轨道重画一次。<paramref name="fingerprint"/> 与上次相同则直接返回
        /// （宿主每秒问一次，缓存没变时不该每秒都重画）。
        /// </summary>
        public void SetCachedRanges(IList<long[]> ranges, int fingerprint)
        {
            if (fingerprint == _cachedFingerprint) return;
            _cachedFingerprint = fingerprint;
            _cachedRanges = ranges;
            InvalidateVisual();
        }

        /// <summary>已缓存区段的填充色。默认比轨道更深（对齐「深色 = 已有缓存」）。</summary>
        public static readonly DependencyProperty CachedRangeColorProperty = DependencyProperty.Register(
            nameof(CachedRangeColor), typeof(Color), typeof(DualThumbTimeline),
            new FrameworkPropertyMetadata(Color.FromRgb(0x10, 0x15, 0x1D), OnVisualChanged));

        public Color CachedRangeColor
        {
            get { return (Color)GetValue(CachedRangeColorProperty); }
            set { SetValue(CachedRangeColorProperty, value); }
        }

        public Color ThumbColor1
        {
            get { return (Color)GetValue(ThumbColor1Property); }
            set { SetValue(ThumbColor1Property, value); }
        }

        public Color ThumbColor2
        {
            get { return (Color)GetValue(ThumbColor2Property); }
            set { SetValue(ThumbColor2Property, value); }
        }

        public Color ThumbHoverColor
        {
            get { return (Color)GetValue(ThumbHoverColorProperty); }
            set { SetValue(ThumbHoverColorProperty, value); }
        }

        public Color TickColor
        {
            get { return (Color)GetValue(TickColorProperty); }
            set { SetValue(TickColorProperty, value); }
        }

        public Color LabelColor
        {
            get { return (Color)GetValue(LabelColorProperty); }
            set { SetValue(LabelColorProperty, value); }
        }

        public Color InfoColor
        {
            get { return (Color)GetValue(InfoColorProperty); }
            set { SetValue(InfoColorProperty, value); }
        }

        /// <summary>吸附点集合（毫秒，升序）</summary>
        public IList<double> SnapPoints { get; private set; }

        /// <summary>吸附当前是否可用（模式非关闭且已加载吸附点）</summary>
        public bool SnapEnabled
        {
            get { return SnapMode != SnapMode.Off && SnapPoints != null && SnapPoints.Count > 0; }
        }

        /// <summary>当前吸住的吸附点（未吸附为 null）</summary>
        public double? SnappedPoint { get { return _stuckPoint; } }

        /// <summary>上次拖拽是否临时绕过了吸附</summary>
        public bool BypassActive { get { return _lastBypass; } }

        /// <summary>是否正在拖拽游标</summary>
        public bool IsDragging
        {
            get { return _mode == Interaction.DragThumb1 || _mode == Interaction.DragThumb2; }
        }

        // ════════════════ 视图缩放 ════════════════

        public double ViewMin { get { EnsureView(); return _viewMin; } }
        public double ViewMax { get { EnsureView(); return _viewMax; } }
        public double ViewCenter { get { return (ViewMin + ViewMax) / 2.0; } }

        public double ZoomFactor
        {
            get
            {
                EnsureView();
                double total = Maximum - Minimum;
                double span = _viewMax - _viewMin;
                if (total <= 0 || span <= 0) return 1;
                return total / span;
            }
        }

        /// <summary>显示完整区间</summary>
        public void ZoomToFit()
        {
            _viewMin = Minimum;
            _viewMax = Maximum;
            _viewValid = true;
            InvalidateVisual();
            RaiseViewChanged();
        }

        /// <summary>放大到当前选区</summary>
        public void ZoomToSelection()
        {
            SetViewRange(Math.Min(Value1, Value2), Math.Max(Value1, Value2));
        }

        /// <summary>移动视图使某个时间点居中（缩放倍数不变）</summary>
        public void CenterOn(double value)
        {
            double span = ViewMax - ViewMin;
            if (span <= 0) span = Math.Max(1, Maximum - Minimum);
            SetViewRange(value - span / 2.0, value + span / 2.0);
        }

        /// <summary>以 anchorValue 为锚点缩放（factor &gt; 1 放大）</summary>
        public void ZoomBy(double factor, double anchorValue)
        {
            if (factor <= 0) return;
            EnsureView();

            double total = Maximum - Minimum;
            double span = _viewMax - _viewMin;
            if (total <= 0 || span <= 0) return;

            double newSpan = span / factor;
            double minSpan = total / Math.Max(1.0, MaxZoomFactor);
            if (newSpan < minSpan) newSpan = minSpan;
            if (newSpan > total) newSpan = total;

            double ratio = (anchorValue - _viewMin) / span;
            ratio = Math.Max(0, Math.Min(1, ratio));

            double newMin = anchorValue - ratio * newSpan;
            SetViewRange(newMin, newMin + newSpan);
        }

        private void SetViewRange(double vmin, double vmax)
        {
            double total = Maximum - Minimum;
            if (total <= 0) return;

            double span = vmax - vmin;
            double minSpan = total / Math.Max(1.0, MaxZoomFactor);
            if (span < minSpan) span = minSpan;
            if (span > total) span = total;

            double center = (vmin + vmax) / 2.0;
            double lo = center - span / 2.0;
            if (lo < Minimum) lo = Minimum;
            if (lo + span > Maximum) lo = Maximum - span;
            if (lo < Minimum) lo = Minimum;

            _viewMin = lo;
            _viewMax = lo + span;
            _viewValid = true;
            InvalidateVisual();
            RaiseViewChanged();
        }

        private void EnsureView()
        {
            if (Maximum - Minimum <= 0)
            {
                _viewMin = Minimum;
                _viewMax = Minimum + 1;
                _viewValid = true;
                return;
            }

            bool ok = _viewValid
                      && _viewMax > _viewMin
                      && _viewMin >= Minimum - 1e-6
                      && _viewMax <= Maximum + 1e-6;
            if (!ok)
            {
                _viewMin = Minimum;
                _viewMax = Maximum;
                _viewValid = true;
            }
        }

        /// <summary>视图范围变化（供外部刻度显示同步）</summary>
        public event EventHandler ViewChanged;

        private void RaiseViewChanged()
        {
            ViewChanged?.Invoke(this, EventArgs.Empty);
        }

        // ════════════════ 吸附点 ════════════════

        /// <summary>设置吸附点集合（毫秒，升序）；传 null / 空集合即关闭吸附效果</summary>
        public void SetSnapPoints(IList<double> points)
        {
            SnapPoints = points;

            // 吸附点会分批到达（先关键帧、转场陆续补进来），这里不要粗暴清掉吸附状态：
            // 只要当前吸附点还在新集合里就继续吸着，避免拖到一半被"松手"。
            if (_stuckPoint.HasValue && !HasSnapPoint(points, _stuckPoint.Value))
                _stuckPoint = null;

            InvalidateVisual();
        }

        private static bool HasSnapPoint(IList<double> points, double value)
        {
            if (points == null) return false;
            foreach (double p in points)
                if (Math.Abs(p - value) < 1e-9) return true;
            return false;
        }

        // ════════════════ 依赖属性回调 ════════════════

        private static void OnVisualChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            ((DualThumbTimeline)d).InvalidateVisual();
        }

        private static void OnRangeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var t = (DualThumbTimeline)d;
            t._viewValid = false;
            // 让游标回到合法范围
            t.CoerceValue(Value1Property);
            t.CoerceValue(Value2Property);
            t.InvalidateVisual();
        }

        private static object CoerceValue1(DependencyObject d, object baseValue)
        {
            var t = (DualThumbTimeline)d;
            double v = (double)baseValue;
            if (v < t.Minimum) v = t.Minimum;
            double hi = t.Maximum;
            if (v > hi) v = hi;
            return v;
        }

        private static object CoerceValue2(DependencyObject d, object baseValue)
        {
            var t = (DualThumbTimeline)d;
            double v = (double)baseValue;
            if (v > t.Maximum) v = t.Maximum;
            if (v < t.Minimum) v = t.Minimum;
            return v;
        }

        private static void OnValue1Changed(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var t = (DualThumbTimeline)d;
            t.InvalidateVisual();
            t.Value1Changed?.Invoke(t, EventArgs.Empty);
            t.ValueChanged?.Invoke(t, EventArgs.Empty);
        }

        private static void OnValue2Changed(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var t = (DualThumbTimeline)d;
            t.InvalidateVisual();
            t.Value2Changed?.Invoke(t, EventArgs.Empty);
            t.ValueChanged?.Invoke(t, EventArgs.Empty);
        }

        // ════════════════ 交互 ════════════════

        public DualThumbTimeline()
        {
            Focusable = true;
            ClipToBounds = true;
            Cursor = Cursors.SizeAll;
            SnapsToDevicePixels = true;
            ContextMenu = BuildZoomMenu();
        }

        private ContextMenu BuildZoomMenu()
        {
            var menu = new ContextMenu();
            menu.Items.Add(MenuItemFor("放大(&I)", () => ZoomBy(1.5, ViewCenter)));
            menu.Items.Add(MenuItemFor("缩小(&O)", () => ZoomBy(1.0 / 1.5, ViewCenter)));
            menu.Items.Add(new Separator());
            menu.Items.Add(MenuItemFor("显示完整区间(&F)", ZoomToFit));
            menu.Items.Add(MenuItemFor("放大到选区(&S)", ZoomToSelection));
            menu.Items.Add(new Separator());
            menu.Items.Add(MenuItemFor("视图居中到起点游标", () => CenterOn(Value1)));
            menu.Items.Add(MenuItemFor("视图居中到终点游标", () => CenterOn(Value2)));
            return menu;
        }

        private static MenuItem MenuItemFor(string header, Action action)
        {
            var mi = new MenuItem { Header = header };
            mi.Click += (s, e) => action();
            return mi;
        }

        protected override void OnMouseWheel(MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            Point p = ToLogical(e.GetPosition(this));
            ZoomBy(e.Delta > 0 ? WheelZoomStep : 1.0 / WheelZoomStep, XToValue(p.X));
            e.Handled = true;
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonDown(e);
            Focus();
            Point p = ToLogical(e.GetPosition(this));
            _lastMouse = p;

            if (Thumb1Rect().Contains(p))
            {
                _stuckPoint = null;
                _mode = Interaction.DragThumb1;
                _dragRaw = Value1;
                ActiveThumb = 1;          // 点谁就微调谁
                _thumbDragged = true;
            }
            else if (Thumb2Rect().Contains(p))
            {
                _stuckPoint = null;
                _mode = Interaction.DragThumb2;
                _dragRaw = Value2;
                ActiveThumb = 2;
                _thumbDragged = true;
            }
            else
            {
                _mode = Interaction.Pan;
            }
            // 一旦开始拖拽/平移就收起悬浮预览，别让它跟着拖挡视线
            if (_hoverShown) { _hoverShown = false; RaiseHover(null, p.X); }
            CaptureMouse();
            InvalidateVisual();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            Point p = ToLogical(e.GetPosition(this));

            if (_mode == Interaction.DragThumb1 || _mode == Interaction.DragThumb2)
            {
                bool isBtn2 = _mode == Interaction.DragThumb2;
                if (_pxPerUnit > 0)
                {
                    double delta = (p.X - _lastMouse.X) / _pxPerUnit;
                    if ((Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift)
                        delta *= FineDragFactor;

                    _dragRaw += delta;

                    if (isBtn2)
                    {
                        if (_dragRaw > Maximum) _dragRaw = Maximum;
                        if (_dragRaw < Value1) _dragRaw = Value1;
                        Value2 = ApplySnap(_dragRaw, true);
                    }
                    else
                    {
                        if (_dragRaw < Minimum) _dragRaw = Minimum;
                        if (_dragRaw > Value2) _dragRaw = Value2;
                        Value1 = ApplySnap(_dragRaw, false);
                    }
                }
                _lastMouse = p;
                InvalidateVisual();
                return;
            }

            if (_mode == Interaction.Pan)
            {
                double dx = p.X - _lastMouse.X;
                _lastMouse = p;
                if (dx != 0 && _pxPerUnit > 0)
                    SetViewRange(_viewMin - dx / _pxPerUnit, _viewMax - dx / _pxPerUnit);
                return;
            }

            // 悬停态 + 光标
            bool h1 = Thumb1Rect().Contains(p);
            bool h2 = Thumb2Rect().Contains(p);
            if (h1 != _hoverThumb1 || h2 != _hoverThumb2)
            {
                _hoverThumb1 = h1;
                _hoverThumb2 = h2;
                InvalidateVisual();
            }
            Cursor = (h1 || h2) ? Cursors.SizeWE : Cursors.SizeAll;

            // 悬浮预览：悬在轨道上（非游标上）就把当前位置报给宿主，由宿主决定取帧与浮窗。
            // 悬在游标上不报 —— 那是要抓去拖的，弹图反而挡手。
            if (h1 || h2)
            {
                if (_hoverShown) { _hoverShown = false; RaiseHover(null, p.X); }
                return;
            }
            _hoverShown = true;
            double t = XToValue(p.X);
            if (t < Minimum) t = Minimum;
            if (t > Maximum) t = Maximum;
            RaiseHover(t, p.X);
        }

        private void RaiseHover(double? ms, double x)
        {
            HoverMoved?.Invoke(this, new TimelineHoverEventArgs { Ms = ms, X = x });
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            base.OnMouseLeftButtonUp(e);
            EndInteraction();
        }

        protected override void OnLostMouseCapture(MouseEventArgs e)
        {
            base.OnLostMouseCapture(e);
            EndInteraction();
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            base.OnMouseLeave(e);
            if (_mode != Interaction.None) return;
            if (_hoverThumb1 || _hoverThumb2)
            {
                _hoverThumb1 = _hoverThumb2 = false;
                InvalidateVisual();
            }
            if (_hoverShown) { _hoverShown = false; RaiseHover(null, 0); }
        }

        private void EndInteraction()
        {
            if (_mode == Interaction.None) return;
            bool draggedThumb = _thumbDragged;
            _mode = Interaction.None;
            _thumbDragged = false;
            _stuckPoint = null;
            _lastBypass = false;
            if (IsMouseCaptured) ReleaseMouseCapture();
            Cursor = Cursors.SizeAll;
            InvalidateVisual();
            if (draggedThumb) InteractionEnded?.Invoke(this, EventArgs.Empty);
        }

        // ════════════════ 逐帧微调 ════════════════

        /// <summary>
        /// 按帧步进游标（frames 可为负）。落点对齐到帧网格，且不受吸附影响——
        /// 逐帧微调的意义就是"精确偏离"吸附点，所以这里刻意绕过吸附与迟滞。
        /// 返回是否真的发生了移动（已到边界 / 帧率未知时为 false）。
        /// </summary>
        public bool StepFrames(bool second, int frames)
        {
            if (frames == 0) return false;

            double step = FrameDurationMs;
            if (step <= 0) return false;

            double cur = second ? Value2 : Value1;

            // 正方向取"严格大于当前值的第一个帧边界"，负方向对称取前一个，
            // 这样从任意位置起步都能精确移动 frames 帧，且反复 ±1 不会漂移。
            double idx = cur / step;
            double newIdx = frames > 0
                ? Math.Floor(idx + 1e-9) + frames
                : Math.Ceiling(idx - 1e-9) + frames;
            double target = newIdx * step;

            // 边界：不越出总区间，也不跨越另一个游标
            double lo, hi;
            if (second)
            {
                lo = Math.Max(Minimum, Value1);
                hi = Maximum;
            }
            else
            {
                lo = Minimum;
                hi = Math.Min(Maximum, Value2);
            }
            if (target < lo) target = lo;
            if (target > hi) target = hi;

            if (Math.Abs(target - cur) < 1e-9) return false;

            _stuckPoint = null;
            _lastBypass = false;

            // 目标跑到视野外时把它带回来，避免"微调到看不见的地方"
            double vmin = ViewMin, vmax = ViewMax;

            // 值变化事件就在下面这一句里同步抛出 —— 它算**旧方案**（普通请求，命中桶就出图）。
            // 精确帧只记账，等宿主在松手 / 松键时来取（R81，见 _pendingExactMs）。
            if (second) Value2 = target;
            else Value1 = target;
            _pendingExactMs = target;

            if (target < vmin || target > vmax) CenterOn(target);
            return true;
        }

        // ════════════════ 按吸附间隔大跨度跳转 ════════════════

        /// <summary>
        /// 按吸附点跨段跳转游标：dir &gt; 0 跳到"当前值之后最近的一个吸附点"，dir &lt; 0 反之。
        /// 吸附点就是当前选中的吸附来源（关键帧 / 转场 / 关键帧+转场），所以每次跳的距离
        /// 正是那种间隔——不必事先知道它有多大，点集本身就是答案。
        /// 若没有吸附点可用（吸附关闭 / 帧率与吸附都未知），退化为约 1 秒的帧步进。
        /// 返回是否真的发生了移动。
        /// </summary>
        public bool StepSnapPoint(bool second, int dir)
        {
            if (dir == 0) return false;

            double cur = second ? Value2 : Value1;

            // 与 StepFrames 相同的边界语义：不越出总区间，也不跨越另一个游标
            double lo, hi;
            if (second) { lo = Math.Max(Minimum, Value1); hi = Maximum; }
            else        { lo = Minimum; hi = Math.Min(Maximum, Value2); }

            double target = cur;
            bool found = false;

            IList<double> pts = SnapPoints;
            if (pts != null && pts.Count > 0)
            {
                // 取"严格超过当前值"里最近的一个：不依赖点集已排序，重复点也不影响
                foreach (double p in pts)
                {
                    if (p < lo - 1e-9 || p > hi + 1e-9) continue;   // 越界或被另一游标挡住

                    if (dir > 0)
                    {
                        if (p > cur + 1e-9 && (!found || p < target)) { target = p; found = true; }
                    }
                    else
                    {
                        if (p < cur - 1e-9 && (!found || p > target)) { target = p; found = true; }
                    }
                }
            }

            if (!found)
            {
                // 没有可用吸附点，或已越过最后一个：退化为约 1 秒的帧步进，
                // 直接复用 StepFrames —— 网格对齐、边界钳制、视图跟随都在那边，行为一致。
                if (FrameDurationMs > 0)
                {
                    int f = Math.Max(1, (int)Math.Round(1000.0 / FrameDurationMs));
                    return StepFrames(second, dir * f);
                }
                target = cur + dir * 1000.0;      // 连帧率都没有时，只按纯时间跳
            }

            if (target < lo) target = lo;
            if (target > hi) target = hi;
            if (Math.Abs(target - cur) < 1e-9) return false;

            _stuckPoint = null;
            _lastBypass = false;

            double vmin = ViewMin, vmax = ViewMax;

            if (second) Value2 = target;
            else Value1 = target;
            _pendingExactMs = target;      // 大跨度跳转同样等松键才补精确帧（R81）

            if (target < vmin || target > vmax) CenterOn(target);
            return true;
        }

        /// <summary>键盘：按 Hotkeys 配置的键位逐帧微调（Shift 时十帧）与按吸附间隔大跨度跳转</summary>
        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);

            HotkeyAction action;
            if (!Hotkeys.Match(Hotkeys.Normalize(e), out action)) return;

            bool second = _activeThumb == 2;

            // 吸附跳转不依赖帧率——吸附点跳跃只需要点集
            if (action == HotkeyAction.JumpPrev)
            {
                if (StepSnapPoint(second, -1)) e.Handled = true;
                return;
            }
            if (action == HotkeyAction.JumpNext)
            {
                if (StepSnapPoint(second, +1)) e.Handled = true;
                return;
            }

            // 打点动作由 CompressView 处理（这里只负责游标移动）
            if (action == HotkeyAction.AddSlice) return;

            if (FrameDurationMs <= 0) return;

            int mult = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift ? 10 : 1;

            if (action == HotkeyAction.PrevFrame)
            {
                if (StepFrames(second, -mult)) e.Handled = true;
            }
            else if (action == HotkeyAction.NextFrame)
            {
                if (StepFrames(second, mult)) e.Handled = true;
            }
        }

        protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnGotKeyboardFocus(e);
            InvalidateVisual();
        }

        protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
        {
            base.OnLostKeyboardFocus(e);
            InvalidateVisual();
        }

        // ════════════════ 吸附计算 ════════════════

        private double ApplySnap(double raw, bool isBtn2)
        {
            _lastBypass = false;

            // 按住 Alt / Ctrl 临时绕过吸附（严格模式下唯一的自由拖动入口）
            ModifierKeys mods = Keyboard.Modifiers;
            bool bypass = (mods & ModifierKeys.Alt) == ModifierKeys.Alt
                          || (mods & ModifierKeys.Control) == ModifierKeys.Control;

            if (SnapEnabled && bypass)
            {
                _lastBypass = true;
                _stuckPoint = null;
                return raw;
            }

            if (!SnapEnabled || _pxPerUnit <= 0)
            {
                _stuckPoint = null;
                return raw;
            }

            // 已吸附：未拖出停顿半径前一直停在该吸附点
            if (_stuckPoint.HasValue)
            {
                if (Math.Abs(raw - _stuckPoint.Value) * _pxPerUnit <= EffectiveRadiusPx(_stuckPoint.Value, SnapReleasePx))
                    return _stuckPoint.Value;
                _stuckPoint = null;
            }

            double nearest;
            if (!TryNearestSnapPoint(raw, isBtn2, out nearest))
            {
                _stuckPoint = null;
                return raw;
            }

            // 靠近才吸附：超出捕获半径就不吸
            if (SnapMode == SnapMode.NearKeyframe
                && Math.Abs(raw - nearest) * _pxPerUnit > EffectiveRadiusPx(nearest, SnapCapturePx))
            {
                _stuckPoint = null;
                return raw;
            }

            _stuckPoint = nearest;
            return nearest;
        }

        /// <summary>生效半径（像素）：取设定值与"到相邻吸附点的像素距离"的较小者</summary>
        private double EffectiveRadiusPx(double point, double configured)
        {
            if (SnapPoints == null || _pxPerUnit <= 0) return configured;

            double minDistPx = double.MaxValue;
            foreach (double p in SnapPoints)
            {
                if (Math.Abs(p - point) < 1e-9) continue;
                double d = Math.Abs(p - point) * _pxPerUnit;
                if (d < minDistPx) minDistPx = d;
            }
            if (minDistPx == double.MaxValue) return configured;
            return Math.Min(configured, minDistPx);
        }

        private bool TryNearestSnapPoint(double raw, bool isBtn2, out double nearest)
        {
            nearest = 0;
            bool found = false;
            double bestDist = double.MaxValue;

            double lo = isBtn2 ? Value1 : Minimum;
            double hi = isBtn2 ? Maximum : Value2;
            bool loInclusive = !isBtn2;
            bool hiInclusive = isBtn2;

            foreach (double p in SnapPoints)
            {
                if (loInclusive ? (p < lo) : (p <= lo)) continue;
                if (hiInclusive ? (p > hi) : (p >= hi)) continue;

                double d = Math.Abs(raw - p);
                if (d < bestDist)
                {
                    bestDist = d;
                    nearest = p;
                    found = true;
                }
            }
            return found;
        }

        // ════════════════ 坐标换算 ════════════════

        /// <summary>是否纵向布局（时间轴自顶向下）</summary>
        private bool IsVertical
        {
            get { return (Orientation)GetValue(OrientationProperty) == System.Windows.Controls.Orientation.Vertical; }
        }

        /// <summary>
        /// 屏幕坐标 → 绘图逻辑坐标。纵向模式把整个横向布局旋转 90° 绘制，
        /// 这里做逆变换，好让命中测试 / 拖拽位移仍用"逻辑 X = 时间轴"这一套统一算。
        /// </summary>
        private Point ToLogical(Point p)
        {
            if (!IsVertical) return p;
            return new Point(p.Y, Math.Max(0, ActualWidth - p.X));
        }

        /// <summary>逻辑坐标下的"横向"总长（纵向时等于控件高度）</summary>
        private double CrossLen { get { return IsVertical ? Math.Max(1, ActualWidth) : Math.Max(1, ActualHeight); } }

        private double XToValue(double x)
        {
            if (_pxPerUnit <= 0) return ViewCenter;
            double v = _viewMin + (x - _leftPx) / _pxPerUnit;
            if (v < _viewMin) v = _viewMin;
            if (v > _viewMax) v = _viewMax;
            return v;
        }

        private Rect Thumb1Rect()
        {
            double x = _leftPx + (Value1 - _viewMin) * _pxPerUnit;
            return new Rect(x - ThumbWidth / 2, 0, ThumbWidth, CrossLen);
        }

        private Rect Thumb2Rect()
        {
            double x = _leftPx + (Value2 - _viewMin) * _pxPerUnit;
            return new Rect(x - ThumbWidth / 2, 0, ThumbWidth, CrossLen);
        }

        // ════════════════ 刻度 ════════════════

        private static readonly double[] NiceTickSteps = new double[]
        {
            20, 50, 100, 200, 500,
            1000, 2000, 5000, 10000, 15000, 20000, 30000,
            60000, 120000, 300000, 600000, 1200000, 1800000,
            3600000, 7200000, 10800000, 21600000, 43200000
        };

        private static double ComputeTickStep(double pxPerUnit, double minPixels)
        {
            foreach (double s in NiceTickSteps)
            {
                if (s * pxPerUnit >= minPixels) return s;
            }
            return NiceTickSteps[NiceTickSteps.Length - 1];
        }

        /// <summary>把毫秒格式化成刻度文字；step 小于 1 秒时带小数位</summary>
        private static string FormatTimeLabel(double value, double step)
        {
            if (value < 0) value = 0;
            long total = (long)Math.Round(value);
            long hours = total / 3600000;
            long rest = total % 3600000;
            long minutes = rest / 60000;
            rest = rest % 60000;
            long seconds = rest / 1000;
            long millis = rest % 1000;

            string head = hours > 0
                ? hours.ToString(CultureInfo.InvariantCulture) + ":" + minutes.ToString("00", CultureInfo.InvariantCulture)
                : minutes.ToString(CultureInfo.InvariantCulture);
            string tail = ":" + seconds.ToString("00", CultureInfo.InvariantCulture);

            int digits = 0;
            if (step > 0 && step < 1000)
                digits = step >= 100 ? 1 : (step >= 10 ? 2 : 3);

            if (digits > 0)
                tail += "." + millis.ToString("000", CultureInfo.InvariantCulture).Substring(0, digits);

            return head + tail;
        }

        private double PixelsPerDip
        {
            get
            {
                var src = PresentationSource.FromVisual(this);
                if (src?.CompositionTarget != null) return src.CompositionTarget.TransformToDevice.M11;
                return 1.0;
            }
        }

        private FormattedText Text(string text, double size, Brush brush, bool bold = false)
        {
            return new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                bold ? _typefaceBold : _typeface, size, brush, PixelsPerDip);
        }

        // ════════════════ 绘制 ════════════════

        protected override void OnRender(DrawingContext dc)
        {
            base.OnRender(dc);
            EnsureView();

            double w = ActualWidth, h = ActualHeight;
            if (w <= 4 || h <= 4) return;

            if (IsVertical)
            {
                // 纵向布局：逻辑画布换成 (h, w)，整体旋转 90° 再平移到 (w,0)，
                // 于是逻辑点 (lx,ly) → 屏幕 (w-ly, lx)：时间轴自上而下铺开。
                // 文字在 RenderAxis / DrawInfoStrip 里再做一次 -90° 反旋转，保证横向可读。
                dc.PushTransform(new TransformGroup
                {
                    Children =
                    {
                        new RotateTransform(90),
                        new TranslateTransform(w, 0)
                    }
                });
                RenderAxis(dc, h, w, true);
                dc.Pop();
                return;
            }

            RenderAxis(dc, w, h, false);
        }

        /// <summary>
        /// 绘制时间轴主体。w / h 为**逻辑画布**尺寸（横向时等于控件宽高；纵向时宽高互换）。
        /// <paramref name="counter"/> 为真表示当前处于旋转坐标系中，文字要反向旋转。
        /// </summary>
        private void RenderAxis(DrawingContext dc, double w, double h, bool counter)
        {
            double viewSpan = _viewMax - _viewMin;
            if (viewSpan <= 0)
            {
                _viewMin = Minimum;
                _viewMax = Maximum;
                viewSpan = Maximum - Minimum;
            }
            if (viewSpan <= 0) viewSpan = 1;

            // ── 垂直分区 ──
            double infoBottom = InfoStripHeight;
            double tickBottom = h - LabelHeight;
            double tickTop = tickBottom - TickLen;
            double thumbTop = infoBottom + 3;
            double thumbBottom = tickTop - 3;
            double thumbHeight = Math.Max(8, thumbBottom - thumbTop);

            double left = SidePad;
            double right = w - SidePad;
            if (right - left < 20) { left = 4; right = w - 4; }

            double trackTop = thumbTop + (thumbHeight - TrackHeight) / 2;

            _leftPx = left;
            _rightPx = right;
            _pxPerUnit = (right - left) / viewSpan;

            var passThrough = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
            passThrough.Freeze();

            // ══ 刻度 ══
            double pxPerUnit = _pxPerUnit;
            double tickStep = ComputeTickStep(pxPerUnit, 56);

            var tickPen = new Pen(new SolidColorBrush(TickColor), 1);
            tickPen.Freeze();
            var labelBrush = new SolidColorBrush(LabelColor);
            labelBrush.Freeze();

            // 基线
            dc.DrawRectangle(new SolidColorBrush(Color.FromArgb(60, TickColor.R, TickColor.G, TickColor.B)),
                null, new Rect(left, tickTop, right - left, 1));

            double firstTick = Math.Ceiling(_viewMin / tickStep) * tickStep;
            for (double v = firstTick; v <= _viewMax + 0.5; v += tickStep)
            {
                double x = left + (v - _viewMin) * pxPerUnit;
                if (x < left - 0.5 || x > right + 0.5) continue;

                dc.DrawRectangle(tickPen.Brush, null, new Rect(x, tickTop, 1, TickLen));

                var ft = Text(FormatTimeLabel(v, tickStep), 10.5, labelBrush);
                DrawLabel(dc, ft, x - ft.Width / 2, tickBottom + 1, counter);
            }

            // ══ 轨道 ══
            var trackBrush = new SolidColorBrush(TrackColor);
            trackBrush.Freeze();
            var radius = TrackHeight / 2;
            dc.DrawRoundedRectangle(trackBrush, null,
                new Rect(left, trackTop, right - left, TrackHeight), radius, radius);

            // ══ 选中区间 ══
            double v1x = left + (Value1 - _viewMin) * pxPerUnit;
            double v2x = left + (Value2 - _viewMin) * pxPerUnit;
            bool v1Outside = v1x < left - 0.5 || v1x > right + 0.5;
            bool v2Outside = v2x < left - 0.5 || v2x > right + 0.5;

            double selL = Math.Max(left, Math.Min(v1x, v2x));
            double selR = Math.Min(right, Math.Max(v1x, v2x));
            if (selR > selL)
            {
                var selBrush = new LinearGradientBrush(
                    Color.FromArgb(230, SelectTrackColor.R, SelectTrackColor.G, SelectTrackColor.B),
                    Color.FromArgb(150, SelectTrackColor.R, SelectTrackColor.G, SelectTrackColor.B),
                    new Point(0, 0), new Point(1, 0));
                selBrush.Freeze();
                dc.DrawRoundedRectangle(selBrush, null,
                    new Rect(selL, trackTop, selR - selL, TrackHeight), radius, radius);
            }

            // ══ 已缓存区段（深色）══
            //
            // 🔴 必须画在**选中区间之上**：默认选区就是整段片（起点 0 / 终点 = 时长），
            // 画在下面等于永远看不见 —— 用户看到的还是那条蓝。
            // 所以这里是「半透明深色覆盖」：蓝色选区仍然透一点出来（选区边界不丢），
            // 有缓存的地方明显更暗，一眼能看出「拖到这儿会立刻出图」。
            if (_cachedRanges != null && _cachedRanges.Count > 0)
            {
                var c = CachedRangeColor;
                var cachedBrush = new SolidColorBrush(Color.FromArgb(190, c.R, c.G, c.B));
                cachedBrush.Freeze();
                var clip = new RectangleGeometry(new Rect(left, trackTop, right - left, TrackHeight), radius, radius);
                clip.Freeze();
                dc.PushClip(clip);
                foreach (long[] r in _cachedRanges)
                {
                    if (r == null || r.Length < 2) continue;
                    double x0 = left + (r[0] - _viewMin) * pxPerUnit;
                    double x1 = left + (r[1] - _viewMin) * pxPerUnit;
                    if (x1 < left || x0 > right) continue;
                    if (x0 < left) x0 = left;
                    if (x1 > right) x1 = right;
                    if (x1 - x0 < 0.6) x1 = x0 + 0.6;
                    dc.DrawRectangle(cachedBrush, null, new Rect(x0, trackTop, x1 - x0, TrackHeight));
                }
                dc.Pop();
            }

            // ══ 吸附点位标记 ══
            if (ShowSnapPoints && SnapPoints != null && SnapPoints.Count > 0 && pxPerUnit > 0)
            {
                var markPen = new Pen(new SolidColorBrush(Color.FromArgb(190, SnapPointColor.R, SnapPointColor.G, SnapPointColor.B)), 1);
                markPen.Freeze();
                double markTop = trackTop - 4;
                double markBottom = trackTop + TrackHeight + 4;
                double lastX = double.NegativeInfinity;

                foreach (double p in SnapPoints)
                {
                    if (p < _viewMin || p > _viewMax) continue;
                    double px = Math.Round(left + (p - _viewMin) * pxPerUnit);
                    if (px <= left || px >= right) continue;
                    if (px - lastX < 3) continue;   // 太密时抽稀
                    lastX = px;
                    dc.DrawRectangle(markPen.Brush, null, new Rect(px, markTop, 1, markBottom - markTop));
                }
            }

            // ══ 越界提示 ══
            if (v1Outside) DrawOutsideMarker(dc, v1x < left, left, right, trackTop, ThumbColor1);
            if (v2Outside) DrawOutsideMarker(dc, v2x < left, left, right, trackTop, ThumbColor2);

            // ══ 游标 ══
            var c1 = ThumbColor1;
            var c2 = ThumbColor2;
            bool kbFocus = IsKeyboardFocusWithin;   // 有键盘焦点时高亮"当前微调目标"，提示 ←/→ 会动谁
            if (_mode == Interaction.DragThumb1 || _hoverThumb1 || (kbFocus && _activeThumb == 1)) c1 = ThumbHoverColor;
            if (_mode == Interaction.DragThumb2 || _hoverThumb2 || (kbFocus && _activeThumb == 2)) c2 = ThumbHoverColor;

            DrawThumb(dc, Math.Max(left, Math.Min(right, v1x)), thumbTop, thumbHeight,
                v1Outside ? Fade(c1) : c1, _mode == Interaction.DragThumb1);
            DrawThumb(dc, Math.Max(left, Math.Min(right, v2x)), thumbTop, thumbHeight,
                v2Outside ? Fade(c2) : c2, _mode == Interaction.DragThumb2);

            // ══ 顶部信息带 ══
            DrawInfoStrip(dc, left, right, counter);
        }

        /// <summary>绘制文字；纵向布局下先绕锚点反向旋转 90°，抵消外层旋转、让文字保持水平</summary>
        private static void DrawLabel(DrawingContext dc, FormattedText ft, double x, double y, bool counter)
        {
            if (counter) dc.PushTransform(new RotateTransform(-90, x, y));
            dc.DrawText(ft, new Point(x, y));
            if (counter) dc.Pop();
        }

        private static Color Fade(Color c)
        {
            return Color.FromArgb(110, c.R, c.G, c.B);
        }

        private void DrawThumb(DrawingContext dc, double cx, double top, double height, Color color, bool active)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();

            double half = ThumbWidth / 2;
            var geo = new StreamGeometry();
            using (var ctx = geo.Open())
            {
                ctx.BeginFigure(new Point(cx - half, top + 3), true, true);
                ctx.LineTo(new Point(cx + half, top + 3), true, false);
                ctx.LineTo(new Point(cx + half, top + height - 3), true, false);
                ctx.LineTo(new Point(cx + 2, top + height), true, false);
                ctx.LineTo(new Point(cx - 2, top + height), true, false);
                ctx.LineTo(new Point(cx - half, top + height - 3), true, false);
            }
            geo.Freeze();

            Pen edge = null;
            if (active)
            {
                edge = new Pen(new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)), 1);
                edge.Freeze();
            }
            dc.DrawGeometry(brush, edge, geo);

            // 抓手
            var gripPen = new Pen(new SolidColorBrush(Color.FromArgb(150, 255, 255, 255)), 1);
            gripPen.Freeze();
            double gy = top + height / 2;
            dc.DrawLine(gripPen, new Point(cx - 3, gy - 4), new Point(cx - 3, gy + 4));
            dc.DrawLine(gripPen, new Point(cx + 3, gy - 4), new Point(cx + 3, gy + 4));
        }

        private void DrawOutsideMarker(DrawingContext dc, bool atLeft, double left, double right,
                                       double trackTop, Color color)
        {
            var brush = new SolidColorBrush(Color.FromArgb(220, color.R, color.G, color.B));
            brush.Freeze();
            double w = 3;
            double x = atLeft ? left : right - w;
            dc.DrawRectangle(brush, null, new Rect(x, trackTop - 5, w, TrackHeight + 10));
        }

        private void DrawInfoStrip(DrawingContext dc, double left, double right, bool counter)
        {
            var infoBrush = new SolidColorBrush(InfoColor);
            infoBrush.Freeze();

            double zoom = ZoomFactor;
            if (zoom > 1.0001)
            {
                string z = "×" + (zoom >= 10 ? zoom.ToString("0") : zoom.ToString("0.0"));
                var ft = Text(z, 10.5, infoBrush);
                DrawLabel(dc, ft, Math.Max(left, right - ft.Width), 2, counter);
            }

            if (_mode == Interaction.DragThumb1 || _mode == Interaction.DragThumb2)
            {
                bool isBtn2 = _mode == Interaction.DragThumb2;
                double v = isBtn2 ? Value2 : Value1;
                string timeText = FileHelperTime(v);

                string tag;
                Brush tagBrush;
                if (_lastBypass)
                {
                    tag = "自由";
                    tagBrush = Opaque(Color.FromRgb(255, 176, 92));
                }
                else if (_stuckPoint.HasValue)
                {
                    tag = string.IsNullOrEmpty(SnapPointLabel) ? "吸附点" : SnapPointLabel;
                    tagBrush = Opaque(SnapPointColor);
                }
                else if (SnapEnabled)
                {
                    tag = "滑动";
                    tagBrush = infoBrush;
                }
                else
                {
                    tag = "";
                    tagBrush = infoBrush;
                }

                var tf = Text(timeText, 10.5, new SolidColorBrush(Color.FromRgb(0xE8, 0xEB, 0xF2)), true);
                DrawLabel(dc, tf, left, 1, counter);

                if (tag.Length > 0)
                {
                    var gf = Text(tag, 10.5, tagBrush, true);
                    DrawLabel(dc, gf, left + tf.Width + 8, 1, counter);
                }
            }
        }

        private static Brush Opaque(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private static string FileHelperTime(double ms)
        {
            if (ms < 0) ms = 0;
            long total = (long)Math.Round(ms);
            long hours = total / 3600000;
            long rest = total % 3600000;
            long minutes = rest / 60000;
            rest %= 60000;
            long seconds = rest / 1000;
            long millis = rest % 1000;

            if (hours > 0)
                return string.Format(CultureInfo.InvariantCulture, "{0}:{1:00}:{2:00}.{3:000}", hours, minutes, seconds, millis);
            return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}.{2:000}", minutes, seconds, millis);
        }
    }
}
