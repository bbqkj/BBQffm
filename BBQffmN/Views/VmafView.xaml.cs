using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Ffm.Services;
using Microsoft.Win32;

namespace Ffm.Views
{
    /// <summary>
    /// 画质评估页（VMAF，R93）。
    /// <para>
    /// 两块拖放槽 + 精度档 + 开始/中断。真正的活儿在 <see cref="VmafService"/>，
    /// 本页只负责取文件、显示进度、把结果翻译成一句人话。
    /// </para>
    /// </summary>
    public partial class VmafView : UserControl
    {
        private readonly AppCore _core = AppCore.Instance;
        private readonly VmafService _vmaf;

        private string _refPath = "";
        private string _disPath = "";
        /// <summary>从压缩页带入时，参考侧要套的旋转 vf（成品已经转过了，基准不转就对不上）</summary>
        private string _refFilter;
        private int _refW, _refH, _disW, _disH;
        private double _refDur, _disDur;
        private bool _running;
        private double[] _lastScores;
        /// <summary>与 <see cref="_lastScores"/> 一一对应的时间（秒）</summary>
        private double[] _lastTimes;
        /// <summary>时间轴总长（秒）</summary>
        private double _chartDur;
        private bool _compact;
        /// <summary>这次结果「想」画曲线；极简下即使想要也不画</summary>
        private bool _chartWanted;

        public VmafView()
        {
            InitializeComponent();

            _vmaf = new VmafService(_core.Ffmpeg);
            CmbPrecision.ItemsSource = VmafService.Precisions;
            CmbPrecision.SelectedIndex = 1;          // 快评
            // 压缩建议的精度档（R102·3）：选项少，直接按上次选的那档恢复
            CmbAdvicePrec.ItemsSource = SuggestPlan.Precisions;
            CmbAdvicePrec.SelectedItem = VmafService.QuerySuggestPrecision();

            // 曲线控件宽度要等布局完成才知道，尺寸一变就重画一次
            Chart.SizeChanged += (s, e) => RenderChart();
            // 压缩页载入新文件后，「预计耗时」要跟着那个文件重算（参考槽空着时按它估）
            _core.VideoLoaded += (path, dur, w, h) => Dispatcher.BeginInvoke(new Action(UpdateAdviceEstimate));
            UpdateEstimate();
            UpdateAdviceEstimate();
        }

        // ════════════════ 文件槽 ════════════════

        private void OnDragOver(object sender, DragEventArgs e)
        {
            FileDropHelper.PreviewDragOver(e);
        }

        private void OnDrop(object sender, DragEventArgs e)
        {
            string[] files = FileDropHelper.Files(e);
            if (files == null) return;
            e.Handled = true;

            string f = files[0];
            if (Directory.Exists(f))
            {
                TxtStatus.Text = "这里只接受文件，不接受文件夹。";
                return;
            }

            // 落点在哪块就填哪块；拖到空白处时按「缺哪个填哪个」分配
            bool toDistorted = IsInside(BoxDis, e);
            if (!toDistorted && !IsInside(BoxRef, e))
                toDistorted = _refPath.Length > 0 && _disPath.Length == 0;

            SetSlot(toDistorted, f);
        }

        private static bool IsInside(FrameworkElement el, DragEventArgs e)
        {
            var p = e.GetPosition(el);
            return p.X >= 0 && p.Y >= 0 && p.X <= el.ActualWidth && p.Y <= el.ActualHeight;
        }

        private void OnPickRef(object sender, MouseButtonEventArgs e) { PickInto(false); }
        private void OnPickDis(object sender, MouseButtonEventArgs e) { PickInto(true); }

        private void PickInto(bool distorted)
        {
            if (_running) return;
            var dlg = new OpenFileDialog
            {
                Title = distorted ? "选择待测视频（成品）" : "选择参考视频（源）",
                Filter = "视频文件|*.mp4;*.mov;*.mkv;*.avi;*.flv;*.ts;*.m4v;*.webm;*.wmv;*.mpg;*.mpeg;*.m3u8|所有文件|*.*"
            };
            if (dlg.ShowDialog() != true) return;
            SetSlot(distorted, dlg.FileName);
        }

        /// <summary>填一个槽（会自动探测宽高 / 时长）</summary>
        private void SetSlot(bool distorted, string path)
        {
            int w, h;
            _vmaf.ProbeSize(path, out w, out h);
            double dur = _vmaf.ProbeDuration(path);
            if (w <= 0 || h <= 0 || dur <= 0)
            {
                TxtStatus.Text = "读不出这个文件的视频信息：" + Path.GetFileName(path);
                return;
            }

            string info = w.ToString(CultureInfo.InvariantCulture) + "×" + h.ToString(CultureInfo.InvariantCulture)
                          + " · 时长 " + TimeSpan.FromSeconds(dur).ToString(@"mm\:ss")
                          + " · " + BitrateOf(path, dur);

            if (distorted)
            {
                _disPath = path; _disW = w; _disH = h; _disDur = dur;
                TxtDisName.Text = Path.GetFileName(path);
                TxtDisInfo.Text = info;
                TxtDisName.ToolTip = path;
            }
            else
            {
                _refPath = path; _refW = w; _refH = h; _refDur = dur;
                _refFilter = null;                  // 手动选的源，不带旋转
                TxtRefName.Text = Path.GetFileName(path);
                TxtRefInfo.Text = info;
                TxtRefName.ToolTip = path;
            }
            UpdateEstimate();
            UpdateAdviceEstimate();
        }

        private static string BitrateOf(string path, double durSec)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists || durSec <= 0.1) return "--";
                double mbps = fi.Length * 8.0 / durSec / 1e6;
                return mbps.ToString("0.0", CultureInfo.InvariantCulture) + " Mbps";
            }
            catch { return "--"; }
        }

        /// <summary>压缩页一键带入：源当参考、生成好的目标当待测（连旋转一起带）</summary>
        private void OnPullFromCompress(object sender, RoutedEventArgs e)
        {
            if (_running) return;

            string src = _core.InputPath;
            string dst = (_core.OutputPath ?? "").Trim().Trim('"');
            if (string.IsNullOrEmpty(src))
            {
                TxtStatus.Text = "压缩裁剪页还没载入处理文件。";
                return;
            }
            if (string.IsNullOrEmpty(dst) || !File.Exists(dst))
            {
                TxtStatus.Text = "目标文件还没生成：" + (dst ?? "(空)");
                return;
            }

            // 🔴 顺序不能反：SetSlot 里会 `_refFilter = null`（手选源不带旋转），
            //    先赋后清等于从来没带过 —— 用户「加了旋转评估变 2.6 分」就是这么来的。
            SetSlot(false, src);
            SetSlot(true, dst);
            _refFilter = _core.RotationFilter();
            if (!string.IsNullOrEmpty(_refFilter))
                TxtStatus.Text = "已带入（参考侧会套 " + _refFilter + " 对齐成品）。";
            else
                TxtStatus.Text = "已带入。";
        }

        // ════════════════ 精度 ════════════════

        private void OnPrecisionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateEstimate();
        }

        private void UpdateEstimate()
        {
            var p = CmbPrecision.SelectedItem as VmafPrecisionProfile;
            double dur = _refDur > 0 && _disDur > 0 ? Math.Min(_refDur, _disDur) : Math.Max(_refDur, _disDur);
            if (p == null || dur <= 0.1)
            {
                LblEstimate.Text = "预计 --";
                return;
            }
            // 非同源模式不算 VMAF，只跑两份无参考画像：各 2 次 ffmpeg、每次只取前 3 秒样本
            if (ChkNoRef.IsChecked == true)
            {
                LblEstimate.Text = "预计 5~10 秒（只测画像）";
                return;
            }
            LblEstimate.Text = "预计" + VmafService.FormatDuration(VmafService.EstimateSeconds(p, dur, _refW, _refH));
        }

        /// <summary>勾上「非同源对比」时刷新预计时间（也顺手把结果区的旧数字清掉，避免看着矛盾）</summary>
        private void OnNoRefChanged(object sender, RoutedEventArgs e)
        {
            if (LblEstimate == null) return;      // XAML 初始化期间兄弟控件可能还没建出来
            UpdateEstimate();
        }

        // ════════════════ 压缩建议的精度 ════════════════

        private void OnAdvicePrecChanged(object sender, SelectionChangedEventArgs e)
        {
            var p = CmbAdvicePrec.SelectedItem as SuggestPrecision;
            if (p == null) return;
            try { AppSettings.Set("ADVICE_PRECISION", p.Id); } catch { }
            UpdateAdviceEstimate();
        }

        /// <summary>
        /// 压缩建议的「预计耗时」。
        /// <para>
        /// 参考槽空着时拿压缩页当前载入的文件估 —— 用户大多是「先把片子拖进压缩页，
        /// 顺手点一下分析」，这时候要他先放参考文件才显示预计时间就本末倒置了。
        /// </para>
        /// </summary>
        private void UpdateAdviceEstimate()
        {
            if (LblAdviceEstimate == null) return;   // XAML 初始化期间兄弟控件还没建出来
            var p = CmbAdvicePrec.SelectedItem as SuggestPrecision
                    ?? SuggestPlan.Find(null);

            int w = _refW, h = _refH;
            double dur = _refDur;
            if (w <= 0 || h <= 0 || dur <= 0)
            {
                w = _core.VideoWidth;
                h = _core.VideoHeight;
                dur = _core.DurationMs / 1000.0;
            }
            double est = SuggestPlan.EstimateSeconds(p, dur, w, h);
            LblAdviceEstimate.Text = est > 0 ? "预计" + VmafService.FormatDuration(est) : "预计 --";
        }

        // ════════════════ 执行 ════════════════

        private async void OnRun(object sender, RoutedEventArgs e)
        {
            if (_running)
            {
                _vmaf.Cancel();
                TxtStatus.Text = "正在中断…";
                return;
            }

            if (string.IsNullOrEmpty(_refPath) || string.IsNullOrEmpty(_disPath))
            {
                TxtStatus.Text = "参考视频和待测视频都要有。";
                return;
            }

            var p = CmbPrecision.SelectedItem as VmafPrecisionProfile ?? VmafService.Precisions[1];
            _running = true;
            BtnRun.Content = "中断评估";
            BarRun.Visibility = Visibility.Visible;
            BarRun.Maximum = Math.Max(1, p.Segments);
            BarRun.Value = 0;
            TxtScore.Visibility = Visibility.Visible;
            TxtScore.Text = "--";
            TxtVerdict.Text = "";
            TxtDetail.Text = "";
            _chartWanted = false;
            UpdateChartVisibility();
            _lastScores = null;
            _lastTimes = null;
            Chart.Children.Clear();
            NoRefPanel.Visibility = Visibility.Collapsed;
            NoRefGrid.Children.Clear();
            NoRefGrid.RowDefinitions.Clear();
            TxtNoRefNote.Text = "";
            TxtStatus.Text = "正在准备…";

            string rp = _refPath, dp = _disPath, rf = _refFilter;
            bool noRef = ChkNoRef.IsChecked == true;
            VmafResult result = null;
            try
            {
                // 每一段都写进「执行日志」（用户报 R94：评估完日志页一条都没有）。
                // AppendLog 本身线程安全（内部 RaiseSafe），后台线程直接调即可。
                result = await Task.Run(() => _vmaf.Run(rp, dp, p, rf,
                    (done, total, text) => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        BarRun.Maximum = Math.Max(1, total);
                        BarRun.Value = done;
                        TxtStatus.Text = text + "…";
                    })),
                    AppendVmafLog, noRef));
            }
            catch (Exception ex)
            {
                TxtStatus.Text = "评估失败：" + ex.Message;
                _core.AppendLog(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + "画质评估异常：" + ex.Message + "\r\n", false);
            }

            _running = false;
            BtnRun.Content = "开始评估";
            BarRun.Visibility = Visibility.Collapsed;

            if (result == null) return;
            if (!result.Ok)
            {
                TxtStatus.Text = "评估未完成：" + result.Error;
                return;
            }
            ShowResult(result);
        }

        // ════════════════ 压缩建议（R102）════════════════

        private bool _advising;
        /// <summary>上一次建议（「填入压缩页」按钮要用）</summary>
        private VmafService.CompressAdvice _lastAdvice;

        /// <summary>
        /// 单文件建议：判有效分辨率 → 试压 → 报体积和实测分。
        /// 只认「参考视频」槽里的文件（那才是源）；没有第二个文件也能跑。
        /// </summary>
        private async void OnAdvice(object sender, RoutedEventArgs e)
        {
            if (_advising)
            {
                _vmaf.Cancel();
                TxtAdviceStatus.Text = "正在中断…";
                return;
            }
            if (_running)
            {
                TxtAdviceStatus.Text = "等这次评估跑完再做。";
                return;
            }
            // 参考视频空着、但压缩页已经载入了文件 → 直接拿它当参考。
            // 压缩建议本来就只分析**一个**文件，没必要先有「成品」才有资格评估
            // （「带入当前文件」那条路要求成品已生成，对只想问问怎么压的人是死路）。
            if ((string.IsNullOrEmpty(_refPath) || !File.Exists(_refPath))
                && !string.IsNullOrEmpty(_core.InputPath) && File.Exists(_core.InputPath))
                SetSlot(false, _core.InputPath);

            if (string.IsNullOrEmpty(_refPath) || !File.Exists(_refPath))
            {
                TxtAdviceStatus.Text = "先把要分析的视频拖到「参考视频」框里。";
                return;
            }

            _advising = true;
            BtnAdvice.Content = "中断";
            BarAdvice.Visibility = Visibility.Visible;
            BarAdvice.Maximum = 3;
            BarAdvice.Value = 0;
            TxtAdvice.Visibility = Visibility.Collapsed;
            TxtAdvice.Text = "";
            BtnApplyAdvice.Visibility = Visibility.Collapsed;
            _lastAdvice = null;
            TxtAdviceStatus.Text = "正在分析…";

            string p = _refPath;
            SuggestPrecision prec = CmbAdvicePrec.SelectedItem as SuggestPrecision
                                                ?? SuggestPlan.Find(null);
            VmafService.CompressAdvice a = null;
            try
            {
                a = await Task.Run(() => _vmaf.Suggest(p, prec,
                    (done, total, text) => Dispatcher.BeginInvoke(new Action(() =>
                    {
                        BarAdvice.Maximum = Math.Max(1, total);
                        BarAdvice.Value = done;
                        TxtAdviceStatus.Text = text;
                    })),
                    AppendVmafLog));
            }
            catch (Exception ex)
            {
                TxtAdviceStatus.Text = "分析失败：" + ex.Message;
                _core.AppendLog(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + "压缩建议异常：" + ex.Message + "\r\n", false);
            }

            _advising = false;
            BtnAdvice.Content = "分析参考视频";
            BarAdvice.Visibility = Visibility.Collapsed;

            if (a == null) return;
            if (!a.Ok)
            {
                TxtAdviceStatus.Text = "没能给出建议：" + a.Error;
                return;
            }

            TxtAdviceStatus.Text = "完成（" + a.ElapsedSec.ToString("0", CultureInfo.InvariantCulture) + " 秒，试压 "
                                 + a.Tried + " 次）";
            TxtAdvice.Text = a.Advice;
            TxtAdvice.Visibility = Visibility.Visible;
            _lastAdvice = a;
            BuildAdviceTable(a);
            // 劝退（建议不要压）时没有参数可填，按钮就别摆着了
            BtnApplyAdvice.Visibility = a.WorthIt ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>
        /// 把「试过哪几档」画成表（R102）。一行一档：分辨率 / CRF / 预估体积 / 实测分，
        /// 最后一张给「推荐」标记。
        /// <para>为什么要有这张表：结论只有一句话，用户看不出「1080p 也试过、就是到不了 92 分」，
        /// 容易觉得是拍脑袋。</para>
        /// </summary>
        private void BuildAdviceTable(VmafService.CompressAdvice a)
        {
            AdviceGrid.Children.Clear();
            AdviceGrid.RowDefinitions.Clear();
            AdviceGrid.ColumnDefinitions.Clear();
            if (a.Rows == null || a.Rows.Count == 0)
            {
                AdviceGrid.Visibility = Visibility.Collapsed;
                return;
            }

            AdviceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            AdviceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
            AdviceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
            AdviceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(64) });
            AdviceGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });

            // 先原尺寸、再按短边从大到小 —— 跟用户在压缩页看到的下拉顺序一致
            var rows = new List<VmafService.AdviceRow>(a.Rows);
            rows.Sort((x, y) =>
            {
                if (x.Side != y.Side) return x.Side == 0 ? -1 : (y.Side == 0 ? 1 : y.Side - x.Side);
                return y.Crf - x.Crf;
            });

            int row = 0;
            AddAdviceRow(row++, "分辨率", "CRF", "预估体积", "实测分", "", false, false);
            foreach (var it in rows)
                AddAdviceRow(row++,
                    it.Side == 0 ? "原尺寸 " + it.W + "×" + it.H : it.Side + "p " + it.W + "×" + it.H,
                    it.Crf > 0 ? it.Crf.ToString(CultureInfo.InvariantCulture) : "--",
                    it.Bytes > 0 ? MbText(it.Bytes) : "--",
                    it.Vmaf >= 0 ? it.Vmaf.ToString("0.0", CultureInfo.InvariantCulture) : "--",
                    // 劝退时把这行叫「最省」而不是「推荐」：结论都说别压了，还挂个「推荐」自相矛盾
                    it.Chosen ? (a.WorthIt ? "推荐" : "最省") : "", false, it.Chosen);
            _adviceRows = rows.Count;
            AdviceGrid.Visibility = (_compact || _adviceRows == 0) ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>对照表只能普通模式看：极简内容区只有 ~339 宽、纵向还不能滚，五行表会把「结果」卡顶出去。</summary>
        private int _adviceRows;

        private void AddAdviceRow(int row, string c0, string c1, string c2, string c3, string c4,
                                  bool header, bool chosen)
        {
            AdviceGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            string[] cells = { c0, c1, c2, c3, c4 };
            for (int i = 0; i < cells.Length; i++)
            {
                var tb = new TextBlock
                {
                    Text = cells[i],
                    Margin = new Thickness(i == 0 ? 0 : 8, 0.5, 0, 0.5),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    FontWeight = header || chosen ? FontWeights.SemiBold : FontWeights.Normal,
                    VerticalAlignment = VerticalAlignment.Center
                };
                if (header)
                {
                    tb.FontSize = 11.5;
                    tb.Foreground = (Brush)FindResource("B.TextDim");
                }
                else if (chosen && i == 4)
                {
                    tb.Foreground = (Brush)FindResource("B.Accent");   // 「推荐」标记
                }
                Grid.SetRow(tb, row);
                Grid.SetColumn(tb, i);
                AdviceGrid.Children.Add(tb);
            }
        }

        private static string MbText(long bytes)
        {
            if (bytes <= 0) return "--";
            double mb = bytes / 1048576.0;
            return mb >= 1024
                ? (mb / 1024).ToString("0.0", CultureInfo.InvariantCulture) + " GB"
                : mb.ToString("0.0", CultureInfo.InvariantCulture) + " MB";
        }

        /// <summary>
        /// 把建议落到压缩页：分辨率 / 编码 / CRF 一次填好再跳过去。
        /// 缩放只在「真的降了」时才给 —— OutW 等于源宽时传 0（原始）。
        /// </summary>
        private void OnApplyAdvice(object sender, RoutedEventArgs e)
        {
            var a = _lastAdvice;
            if (a == null || !a.Ok) return;

            int shortSide = a.OutW < a.SrcW ? Math.Min(a.OutW, a.OutH) : 0;
            // 源宽高一起带过去：压缩页可能还没载入这份文件（VideoWidth=0），
            // 少了它输出下拉列不出档位，填进去的分辨率会被当场清掉（R102·2）。
            _core.ApplyCompressAdvice(shortSide, a.EncoderId, a.Crf, a.SrcW, a.SrcH);

            var w = Window.GetWindow(this) as MainWindow;
            if (w != null) w.GoToCompress();
        }

        /// <summary>
        /// 把一条评估日志按**物理行**写进「执行日志」，每行前面加时间戳。
        /// <para>
        /// 🔴 不能用带 header 的 <c>AppendLog(arg)</c>：那种格式是「时间 + 【状态】」独占一行、
        /// 内容另起一行，评估一次会翻倍成十几行。这里走原样拼接，自己在行首补时间（R95 用户要求）。
        /// 每条仍以 <c>\r\n</c> 收尾 —— 否则「第 N 段」会全挤在上一行尾巴上。
        /// </para>
        /// </summary>
        private void AppendVmafLog(string block)
        {
            if (string.IsNullOrEmpty(block)) return;
            foreach (string raw in block.Split('\n'))
            {
                string line = raw.TrimEnd('\r');
                if (line.Length == 0) continue;
                _core.AppendLog(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + line + "\r\n", false);
            }
        }

        private void ShowResult(VmafResult r)
        {
            // R101：非同源（两个文件不是同一段内容）时没有 VMAF 分可给 —— 硬给一个
            // 个位数分数只会让人以为「压坏了」。改显示无参考画像的并排表。
            if (r.NoRefMode) { ShowNoRefResult(r); return; }
            NoRefPanel.Visibility = Visibility.Collapsed;

            TxtScore.Visibility = Visibility.Visible;
            TxtScore.Text = r.Mean.ToString("0.0", CultureInfo.InvariantCulture);
            TxtVerdict.Text = Verdict(r.Mean);

            int okSegs = r.Segments.Count(s => string.IsNullOrEmpty(s.Error));
            TxtDetail.Text = string.Format(CultureInfo.InvariantCulture,
                "最低分段 {0:0.0} · 最高 {1:0.0} · {2} 帧 · 用时 {3:0.0} 秒 · {4} 段 · {5}",
                r.Min, r.Max, r.FrameCount, r.ElapsedSec, okSegs,
                r.PairedByIndex ? "按帧序号配对" : "按帧率重采样配对");

            // 🔴 VMAF 不是绝对刻度：实测同一文件自比，1080p 得 99.66、320×240 只有 97.8。
            //    低分辨率下模型外推不准（v0.6.1 是按 1080p 内容训的），必须提示，
            //    别让用户以为「原片自比都不到 100 = 我的片子坏了」。
            if (_refW > 0 && _refW < 480)
                TxtDetail.Text += "　（参考视频宽仅 " + _refW.ToString(CultureInfo.InvariantCulture)
                                + " 像素，VMAF 在小分辨率下偏保守，结果仅供参考）";

            // R101：自动对齐了起始时间差就说清楚，否则用户会以为自己片子有问题
            if (Math.Abs(r.TimeOffsetSec) > 0.005)
                TxtDetail.Text += "　（两个文件起始时间差 "
                                + r.TimeOffsetSec.ToString("+0.000;-0.000", CultureInfo.InvariantCulture)
                                + " 秒，已自动对齐后再比）";

            // R101：分数不高 + 两边分辨率差很多 = 大概率不是「压前压后」，而是两个独立版本。
            // 这种分数只能说明「差多少」，说不了「谁更好」，要引导用户去用无参考对比。
            double mpRef = _refW * (double)_refH, mpDis = _disW * (double)_disH;
            if (r.Mean < 85 && mpRef > 0 && mpDis > 0)
            {
                double ratio = mpRef / mpDis;
                if (ratio > 1.5 || ratio < 1 / 1.5)
                    TxtDetail.Text += "　两边分辨率差得多而分数不高，这可能不是「压前压后」的关系"
                                    + " —— 想判断谁的画质更好，请勾选上面的「非同源对比」。";
            }

            // 时间轴曲线：所有精度档都画（抽样档在各自的时间位置分段显示）
            _chartWanted = r.FrameScores != null && r.FrameTimes != null
                           && r.FrameScores.Length > 1 && r.FrameTimes.Length == r.FrameScores.Length;
            UpdateChartVisibility();
            if (_chartWanted)
            {
                _lastScores = r.FrameScores;
                _lastTimes = r.FrameTimes;
                _chartDur = r.DurationSec > 0 ? r.DurationSec : r.FrameTimes[r.FrameTimes.Length - 1];
                ChartHint.Text = "逐帧分（横轴 = 时间，纵轴 40~100）"
                               + (r.Segments.Count > 1 && r.Segments.Count < 6 ? "・空白处 = 没抽样的片段" : "");
                RenderChart();
            }

            // R98：成品被旋转/翻转时，参考侧没套同一段 vf 会得到个位数分数（用户报 2.6）。
            // 这里把实际套的几何说清楚，别让人以为片子坏了。
            TxtStatus.Text = string.IsNullOrEmpty(r.GeometryFilter)
                ? "完成。"
                : "完成。参考侧已套 " + r.GeometryFilter + "，与成品的旋转/翻转对齐。";
        }

        /// <summary>
        /// 非同源（无参考）结果展示。
        /// <para>
        /// 🔴 这里**不显示分数**：两个不是同一段内容的文件之间不存在「分数」，
        /// 硬凑一个数字（VMAF 只会给 5~20 分）会让用户以为成品压坏了。
        /// 能说清的只有「谁在哪些项上更好」，所以给并排表。
        /// </para>
        /// </summary>
        private void ShowNoRefResult(VmafResult r)
        {
            // 没有分数可显示，40 号的大「—」只占一行的位置（表格因此会被挤到窗口外）
            TxtScore.Visibility = Visibility.Collapsed;
            TxtVerdict.Text = r.NoRefVerdict;
            TxtDetail.Text = "按「非同源对比」处理：这两个文件之间 VMAF 没有可比性"
                           + "（起点 / 分辨率 / 编码不同，拿分数高低当画质好坏会误导），"
                           + "所以改测各自的无参考指标 —— 全程本机 ffmpeg 计算，不上传、不联网"
                           + (string.IsNullOrEmpty(r.RangeNote) ? "。" : "。" + r.RangeNote + "。");
            TxtStatus.Text = "完成。";

            _chartWanted = false;
            UpdateChartVisibility();

            // 极简模式（418 高、纵向不滚动）放不下 9 行表 —— 只留结论，明细回普通模式看
            if (_compact)
            {
                NoRefPanel.Visibility = Visibility.Collapsed;
                TxtVerdict.Text += "　明细表在普通模式下显示。";
                return;
            }

            NoRefPanel.Visibility = Visibility.Visible;
            RenderNoRefTable(r);
            TxtNoRefNote.Text = "块效应 / 模糊度 / 边缘强度都量在**同一尺寸**（"
                             + r.RefProfile.EvalW + "×" + r.RefProfile.EvalH
                             + "）上，否则跨分辨率没法比。加粗 = 该项更好。";
        }

        /// <summary>把并排表画成 Grid（每行三列：项目 / 参考 / 待测），列宽固定不会错位</summary>
        private void RenderNoRefTable(VmafResult r)
        {
            NoRefGrid.Children.Clear();
            NoRefGrid.RowDefinitions.Clear();
            NoRefGrid.ColumnDefinitions.Clear();
            NoRefGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(92) });
            NoRefGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            NoRefGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            int row = 0;
            AddNoRefRow(row++, "项目", "参考 " + r.RefProfile.Name, "待测 " + r.DisProfile.Name, 0, true);
            foreach (var it in r.NoRefRows)
                AddNoRefRow(row++, it.Label, it.A, it.B, it.Better, false);
        }

        private void AddNoRefRow(int row, string c0, string c1, string c2, int better, bool header)
        {
            NoRefGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (int i = 0; i < 3; i++)
            {
                bool win = !header && ((i == 1 && better < 0) || (i == 2 && better > 0));
                var tb = new TextBlock
                {
                    Text = i == 0 ? c0 : (i == 1 ? c1 : c2),
                    Margin = new Thickness(i == 0 ? 0 : 8, 0.5, 0, 0.5),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    FontWeight = header || win ? FontWeights.SemiBold : FontWeights.Normal
                };
                if (header) tb.FontSize = 11.5;
                else tb.SetResourceReference(TextBlock.StyleProperty, "T.Caption");
                // 🔴 Grid 没有 AutomationPeer，整块在 UIA 树里看不见（自检抓不到）。
                //    TextBlock 有，但必须给 Id —— 靠文字找会被翻译/改词弄坏。
                System.Windows.Automation.AutomationProperties.SetAutomationId(
                    tb, "NoRefCell_" + row.ToString(CultureInfo.InvariantCulture)
                      + "_" + i.ToString(CultureInfo.InvariantCulture));
                Grid.SetRow(tb, row);
                Grid.SetColumn(tb, i);
                NoRefGrid.Children.Add(tb);
            }
        }

        /// <summary>
        /// 曲线是否显示 = 「这次结果有逐帧分」且「不在极简模式」。
        /// 极简窗口只有 418 高，三张卡塞满之后再要 98 像素的曲线就会把「结果」卡顶出可视区，
        /// 而本页纵向滚动条是 Disabled（同压缩页约定：极简不许出滚动条）。
        /// </summary>
        private void UpdateChartVisibility()
        {
            bool on = _chartWanted && !_compact;
            Chart.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
            ChartHint.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>分数 → 一句人话（阈值沿用 Netflix 的通行分档）</summary>
        private static string Verdict(double v)
        {
            if (v >= 98) return "几乎无损：跟原片看不出差别。";
            if (v >= 95) return "观感无损：正常观看距离看不出来。";
            if (v >= 90) return "细看能察觉：暂停对比才会发现细节变软。";
            if (v >= 80) return "能看出变差：压缩痕迹已经可以辨认。";
            return "明显变差：建议提高画质档位，或换更省码率的编码器。";
        }

        /// <summary>
        /// 画时间轴曲线（R95）。
        /// <para>
        /// 横轴 = **时间**（0 → 片长），不是帧序号 —— 抽样档只算了几段，按帧序号排会把
        /// 三段首尾相接画成一条假曲线，看着像「整片都在 90 分」。按时间摆之后，
        /// 没抽样的区间就是空白，一眼能看出哪段没测。
        /// </para>
        /// <para>
        /// 段与段的间隔超过「平均帧距 × 8」就断开、另起一条折线（同一个 PathGeometry 的
        /// 多个 Figure），绝不用线段把两段硬连起来。
        /// </para>
        /// </summary>
        private void RenderChart()
        {
            if (_lastScores == null || _lastTimes == null) return;
            int n = Math.Min(_lastScores.Length, _lastTimes.Length);
            if (n < 2) return;

            double w = Chart.ActualWidth, h = Chart.ActualHeight;
            if (w <= 20 || h <= 30) return;

            Chart.Children.Clear();

            const double left = 24, right = 10, top = 6, bottom = 15;
            double pw = Math.Max(1, w - left - right);
            double ph = Math.Max(1, h - top - bottom);
            const double vMin = 40, vMax = 100;
            double dur = _chartDur > 0.05 ? _chartDur : _lastTimes[n - 1];

            Func<double, double> px = t => left + Math.Min(1, Math.Max(0, t / Math.Max(0.001, dur))) * pw;
            Func<double, double> py = v =>
                top + (1 - (Math.Min(vMax, Math.Max(vMin, v)) - vMin) / (vMax - vMin)) * ph;

            var grid = new SolidColorBrush(Color.FromArgb(46, 140, 148, 160));
            var labelStyle = (Style)FindResource("T.Caption");

            // 纵轴刻度 + 横线
            foreach (double v in new[] { 100.0, 80.0, 60.0, 40.0 })
            {
                double y = py(v);
                Chart.Children.Add(new System.Windows.Shapes.Line
                {
                    X1 = left, Y1 = y, X2 = left + pw, Y2 = y,
                    Stroke = grid, StrokeThickness = 1, SnapsToDevicePixels = true
                });
                var tb = new TextBlock
                {
                    Text = ((int)v).ToString(CultureInfo.InvariantCulture),
                    Style = labelStyle, FontSize = 9.5, Opacity = 0.6,
                    Width = 22, TextAlignment = TextAlignment.Right
                };
                Canvas.SetLeft(tb, 0);
                Canvas.SetTop(tb, y - 7);
                Chart.Children.Add(tb);
            }

            // 横轴刻度：0 / 中点 / 片尾
            var times = new[] { 0.0, dur / 2, dur };
            var aligns = new[] { TextAlignment.Left, TextAlignment.Center, TextAlignment.Right };
            for (int i = 0; i < times.Length; i++)
            {
                var tb = new TextBlock
                {
                    Text = TimeText(times[i]),
                    Style = labelStyle, FontSize = 9.5, Opacity = 0.6,
                    Width = 40, TextAlignment = aligns[i]
                };
                Canvas.SetLeft(tb, px(times[i]) - (i == 1 ? 20 : (i == 2 ? 40 : 0)));
                Canvas.SetTop(tb, top + ph + 2);
                Chart.Children.Add(tb);
            }

            // 平均帧距（用来判断「两帧之间是不是断档」）
            double avgStep = n > 1 ? Math.Abs(_lastTimes[n - 1] - _lastTimes[0]) / (n - 1) : 0;
            double gapLimit = Math.Max(0.4, avgStep * 8);

            var geo = new PathGeometry();
            PathFigure fig = null;
            PolyLineSegment seg = null;
            for (int i = 0; i < n; i++)
            {
                bool gap = i > 0 && (_lastTimes[i] - _lastTimes[i - 1]) > gapLimit;
                var p = new Point(px(_lastTimes[i]), py(_lastScores[i]));
                if (fig == null || gap)
                {
                    fig = new PathFigure { StartPoint = p, IsFilled = false, IsClosed = false };
                    seg = new PolyLineSegment();
                    fig.Segments.Add(seg);
                    geo.Figures.Add(fig);
                }
                seg.Points.Add(p);
            }

            Chart.Children.Add(new System.Windows.Shapes.Path
            {
                Data = geo,
                Stroke = new SolidColorBrush(Color.FromRgb(0x37, 0x8A, 0xDD)),
                StrokeThickness = 1.2,
                StrokeLineJoin = PenLineJoin.Round
            });
        }

        /// <summary>秒 → <c>m:ss</c></summary>
        private static string TimeText(double sec)
        {
            if (sec < 0) sec = 0;
            int total = (int)Math.Round(sec);
            return (total / 60).ToString(CultureInfo.InvariantCulture) + ":"
                 + (total % 60).ToString("00", CultureInfo.InvariantCulture);
        }

        // ════════════════ 极简模式 ════════════════

        /// <summary>
        /// 极简（651 逻辑宽）：卡片内边距 / 字号压一档，两个槽（各 400 宽）自然改成上下堆叠。
        /// 普通模式不做任何覆盖。
        /// </summary>
        public void ApplyCompactMode(bool on)
        {
            _compact = on;
            // 建议对照表只在普通模式出现（极简窄 + 不能纵向滚，容易把下面几张卡顶出去）
            AdviceGrid.Visibility = (_compact || _adviceRows == 0) ? Visibility.Collapsed : Visibility.Visible;
            // 极简 418 高：文件/评估两张卡已经占满一屏，建议卡无论如何都在可视区外且**不能滚**，
            // 与其留一张够不着的卡，不如整张收起（与「非同源对比」复选框同一个处理）。
            CardAdvice.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
            PageScroll.VerticalScrollBarVisibility =
                on ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;

            foreach (var card in new[] { CardFiles, CardRun, CardAdvice, CardResult })
            {
                card.Padding = on ? new Thickness(7, 2, 7, 2) : new Thickness(14, 21, 14, 12);
                card.Margin = on ? new Thickness(0, 0, 0, 2) : new Thickness(0, 0, 0, 12);
            }

            foreach (var cap in new[] { CapFiles, CapRun, CapAdvice, CapResult })
            {
                cap.FontSize = on ? 11 : 12.5;
            }
            // 骑线标题的负边距：普通 -30（卡片 padding 顶 21）、极简 -4（顶 2）。
            // 「文件」那张卡的标题行带右侧按钮，负边距挂在整行 Grid 上（同压缩页 RowCapFiles）。
            RowCapFiles.Margin = on ? new Thickness(0, -4, 0, 3) : new Thickness(0, -30, 0, 10);
            CapRun.Margin = on ? new Thickness(0, -4, 0, 3) : new Thickness(0, -30, 0, 10);
            CapAdvice.Margin = on ? new Thickness(0, -4, 0, 3) : new Thickness(0, -30, 0, 10);
            CapResult.Margin = on ? new Thickness(0, -4, 0, 3) : new Thickness(0, -30, 0, 10);

            CmbPrecision.FontSize = on ? 11 : (double)FindResource("FontSizeNormal");
            CmbPrecision.Height = on ? 25 : double.NaN;
            CmbPrecision.MinHeight = 0;
            CmbAdvicePrec.FontSize = on ? 11 : (double)FindResource("FontSizeNormal");
            CmbAdvicePrec.Height = on ? 25 : double.NaN;
            CmbAdvicePrec.MinHeight = 0;

            // 极简不显示「非同源对比」开关：418 高的窗口每多一行都在挤「结果」卡，
            // 而且自动降级本来就会在需要时自己切过去，极简下不勾也能用。
            ChkNoRef.Visibility = on ? Visibility.Collapsed : Visibility.Visible;

            foreach (var b in new[] { BtnRun, BtnPullFromCompress, BtnAdvice })
            {
                b.FontSize = on ? 11 : (double)FindResource("FontSizeNormal");
                b.Height = on ? 24 : double.NaN;
                b.MinHeight = on ? 0 : 24;
            }

            // 两个槽：普通并排两列，极简（内容区只有 ~339 宽）改成上下两行
            if (on)
            {
                Grid.SetColumn(BoxDis, 0);
                Grid.SetRow(BoxDis, 1);
                BoxDis.Margin = new Thickness(0, 6, 0, 0);
                BoxRef.Margin = new Thickness(0);
            }
            else
            {
                Grid.SetColumn(BoxDis, 1);
                Grid.SetRow(BoxDis, 0);
                BoxDis.Margin = new Thickness(4, 0, 0, 0);
                BoxRef.Margin = new Thickness(0, 0, 4, 0);
            }
            // 极简槽高 78 → 66：纵向叠起来占 150，418 高的窗口里再高就把「结果」卡挤下去
            foreach (var box in new[] { BoxRef, BoxDis })
                box.Height = on ? 66 : 92;
            TxtScore.FontSize = on ? 28 : 40;

            // 曲线极简不画（见 UpdateChartVisibility）
            UpdateChartVisibility();
        }
    }
}
