using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Ffm.Services;
using Microsoft.Win32;

namespace Ffm.Views
{
    public partial class BatchView : UserControl
    {
        private readonly AppCore _core = AppCore.Instance;
        private readonly ObservableCollection<string> _files = new ObservableCollection<string>();
        private readonly ObservableCollection<string> _failed = new ObservableCollection<string>();

        private Point _dragStart;
        private string _dragItem;

        private const string IndexFormat = "FfmBatchIndex";

        public BatchView()
        {
            InitializeComponent();
            LstFiles.ItemsSource = _files;
            LstFailed.ItemsSource = _failed;

            // 批处理里"目标已存在"这类跳过项也记进失败 / 跳过列表（旧版语义）
            _core.BatchSkipped += OnBatchSkipped;

            Drop += OnRootDrop;
        }

        /// <summary>
        /// 极简模式：把本页整体缩一档，与压缩裁剪页保持同一套紧凑比例。
        /// 普通模式不做任何覆盖（全部走全局样式）。必须在关掉极简时**完全还原**。
        /// </summary>
        public void ApplyCompactMode(bool on)
        {
            foreach (var card in new[] { CardFiles, CardOutput, CardOps, CardFailed })
            {
                card.Padding = on ? new Thickness(8, 2, 8, 2) : new Thickness(14, 21, 14, 12);
                // 二·2：卡片间距 4 → 2（与压缩页同档），省出的高度让给文件列表
                card.Margin = on ? new Thickness(0, 0, 0, 2) : new Thickness(0, 0, 0, 12);
            }
            foreach (var cap in new[] { CapFiles, CapOutput, CapOps, CapFailed })
            {
                cap.FontSize = on ? 11 : 12.5;
                cap.Margin = new Thickness(0);
            }
            RowFilesCap.Margin = on ? new Thickness(0, -6, 0, 3) : new Thickness(0, -30, 0, 10);
            RowFailedCap.Margin = on ? new Thickness(0, -6, 0, 3) : new Thickness(0, -30, 0, 10);
            CapOutput.Margin = on ? new Thickness(0, -6, 0, 3) : new Thickness(0, -30, 0, 10);
            CapOps.Margin = on ? new Thickness(0, -6, 0, 3) : new Thickness(0, -30, 0, 10);

            // 输出行：输入框压到 25 高、按钮收一档（极简下不显示「浏览…」，与压缩页一致）
            TxtOutput.Height = on ? 25 : double.NaN;
            TxtOutput.FontSize = on ? 12 : (double)FindResource("FontSizeNormal");
            TxtOutput.Padding = on ? new Thickness(4, 0, 4, 0) : new Thickness(8, 5, 8, 5);
            BtnBrowseOutput.Visibility = on ? Visibility.Collapsed : Visibility.Visible;

            // 文件列表 = 本页占比最大的控件（旧版 listBox1 就是主区域），
            // 极简下仍让它吃掉剩余高度，其余卡片都贴 Auto。失败列表压到最小。
            // 二·2：按钮变小省出的空间让给文件列表 —— 下限 120→160，失败列表 52→46。
            LstFiles.MinHeight = on ? 160 : 150;
            LstFailed.Height = on ? 46 : 74;

            // 文件列表工具栏按钮：极简下整排收到 20 高、图标按钮 22 宽
            foreach (var b in new[] { BtnAddFiles, BtnClearAll })
            {
                b.Height = on ? 20 : double.NaN;
                b.MinHeight = on ? 0 : 30;
                // 二·1：字号再缩小一档（10 → 9）
                b.FontSize = on ? 9 : (double)FindResource("FontSizeNormal");
                // 高度只有 20，上下内边距必须一起收，否则文字被裁（BtnBase 默认 14,7）
                b.Padding = on ? new Thickness(6, 0, 6, 0) : new Thickness(14, 7, 14, 7);
                // XAML 未设 MinWidth：普通模式清除本地值恢复到默认（MinWidth 不接受 NaN）
                if (on) b.MinWidth = 0; else b.ClearValue(FrameworkElement.MinWidthProperty);
            }
            foreach (var b in new[] { BtnMoveUp, BtnMoveDown, BtnRemoveSel })
            {
                b.Width = on ? 22 : 32;
                b.Height = on ? 20 : 30;
                b.MinHeight = on ? 0 : 0;
                // 二·1：字号再缩小一档（10 → 9）
                b.FontSize = on ? 9 : 13;
            }

            // 「操作」卡四个按钮：极简下压扁、字号小一档
            // MinWidth 按 XAML 各自的原值还原（批量压缩 96 / 合并视频 90 / 其余无）
            foreach (var b in new[] { BtnBatchCompress, BtnMergeVideo, BtnMergeAV1, BtnMergeAV2 })
            {
                // 二·2：高度 22 → 20、去掉底部外边距（单行时白占 3px），操作卡更矮
                b.Height = on ? 20 : double.NaN;
                b.MinHeight = on ? 0 : 30;
                // MinWidth 不接受 NaN，按 XAML 各自原值还原或用 ClearValue 恢复默认
                if (on) b.MinWidth = 0;
                else if (b == BtnBatchCompress) b.MinWidth = 96;
                else if (b == BtnMergeVideo) b.MinWidth = 90;
                else b.ClearValue(FrameworkElement.MinWidthProperty);
                // 二·1：字号再缩小一档（10 → 9）
                b.FontSize = on ? 9 : (double)FindResource("FontSizeNormal");
                b.Padding = on ? new Thickness(6, 0, 6, 0) : new Thickness(14, 7, 14, 7);
                b.Margin = on ? new Thickness(0, 0, 3, 0) : new Thickness(0, 0, 8, 8);
            }

            // 失败列表标题行的「清空」：极简下跟着小一档（二·1：10 → 9）
            BtnClearFailed.FontSize = on ? 9 : 11;
            BtnClearFailed.Padding = on ? new Thickness(6, 0, 6, 0) : new Thickness(7, 2, 7, 2);

            // 二·2：操作卡底部的状态提示行极简下收掉（省一整行高度给文件列表）——
            // 批量执行进度仍由底部状态栏（进度条 + 详情）实时反馈，不丢信息。
            LblHint.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>批处理跳过的条目（AppCore 已切回 UI 线程）</summary>
        private void OnBatchSkipped(string path, string reason)
        {
            _failed.Add("[" + reason + "] " + path);
        }

        /// <summary>
        /// 选中列表项时显示文件名与大小 —— 旧版 listBox1_SelectedValueChanged 会回填文件大小标签，
        /// 重构后一度丢失，这里补回：列表里直接核对文件量级，不必去资源管理器看。
        /// </summary>
        private void OnListSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            string f = LstFiles.SelectedItem as string;
            LblSelected.Text = DescribeSelection(f);
        }

        private static string DescribeSelection(string file)
        {
            if (string.IsNullOrEmpty(file)) return "";

            string size;
            try
            {
                size = File.Exists(file) ? FileHelper.FormatSize(new FileInfo(file).Length) : "文件不存在";
            }
            catch { size = "—"; }

            return "选中：" + Path.GetFileName(file) + "（" + size + "）";
        }

        private void OnAddFiles(object sender, RoutedEventArgs e)
        {
            var dlg = new OpenFileDialog
            {
                Title = "添加文件",
                Multiselect = true,
                Filter = "媒体文件|*.mp4;*.3gp;*.avi;*.flv;*.mov;*.rmvb;*.wmv;*.mpg;*.mpeg;*.rm;*.ram;*.swf;*.gif;*.ts;*.m3u8;*.mp3|所有文件|*.*"
            };
            if (dlg.ShowDialog() == true) AddFiles(dlg.FileNames);
        }

        private void AddFiles(IEnumerable<string> files)
        {
            if (files == null) return;
            string first = null;

            foreach (string f in files)
            {
                if (string.IsNullOrEmpty(f)) continue;
                _files.Add(f);
                if (first == null) first = f;
            }

            if (first != null && _files.Count == 1 && !first.Contains(".mp3") && string.IsNullOrWhiteSpace(TxtOutput.Text))
                TxtOutput.Text = FileHelper.CoverPath(first, "_", true, _core.SuffixToMp4, _core.SuffixToJpg);

            LblHint.Text = _files.Count + " 个文件（其中音频 " + _files.Count(x => x.Contains(".mp3")) + " 个）";
            LblSelected.Text = DescribeSelection(LstFiles.SelectedItem as string);
        }

        // ════════════════ 列表拖放 ════════════════

        /// <summary>
        /// 「目标文件」框上的拖放 —— 与压缩页**同一套事件名 + 同一份实现**（<see cref="FileDropHelper"/>）。
        /// TextBox 基类把 <c>AllowDrop</c> 默认成 true，文件拖上来先被它吃掉（只认文本 →
        /// 判定不可放置、光标变禁止、<c>Handled=true</c>），所以必须在 Preview（隧道）阶段拦一手。
        /// </summary>
        private void OnInputBoxDragOver(object sender, DragEventArgs e)
        {
            FileDropHelper.PreviewDragOver(e);
        }

        private void OnInputBoxDrop(object sender, DragEventArgs e)
        {
            FileDropHelper.DropToOutput(TxtOutput, e,
                _files.Count > 0 ? Path.GetFileName(_files[0]) : null);
        }

        private void OnListDragOver(object sender, DragEventArgs e)
        {
            e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent(IndexFormat)
                ? DragDropEffects.Move
                : DragDropEffects.None;
            e.Handled = true;
        }

        private void OnListMouseDown(object sender, MouseButtonEventArgs e)
        {
            _dragStart = e.GetPosition(null);
            _dragItem = null;

            var item = ItemsControl.ContainerFromElement(LstFiles, e.OriginalSource as DependencyObject) as ListBoxItem;
            if (item != null) _dragItem = item.DataContext as string;
        }

        private void OnListMouseMove(object sender, MouseEventArgs e)
        {
            if (e.LeftButton != MouseButtonState.Pressed || _dragItem == null) return;

            Point now = e.GetPosition(null);
            if (Math.Abs(now.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(now.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;

            var data = new DataObject(IndexFormat, _dragItem);
            DragDrop.DoDragDrop(LstFiles, data, DragDropEffects.Move);
        }

        private void OnListDrop(object sender, DragEventArgs e)
        {
            if (e.Data.GetDataPresent(DataFormats.FileDrop))
            {
                AddFiles((string[])e.Data.GetData(DataFormats.FileDrop));
                e.Handled = true;
                return;
            }

            if (e.Data.GetDataPresent(IndexFormat))
            {
                string dragged = (string)e.Data.GetData(IndexFormat);
                if (dragged == null) { e.Handled = true; return; }

                Point p = e.GetPosition(LstFiles);
                int targetIndex = _files.IndexOf(dragged);

                var hit = ItemsControl.ContainerFromElement(LstFiles, (DependencyObject)e.OriginalSource) as ListBoxItem;
                if (hit != null)
                {
                    string over = hit.DataContext as string;
                    int idx = _files.IndexOf(over);
                    if (idx >= 0) targetIndex = (p.Y > hit.ActualHeight / 2) ? idx + 1 : idx;
                }
                else if (_files.Count > 0)
                {
                    targetIndex = _files.Count;
                }

                int from = _files.IndexOf(dragged);
                if (from >= 0)
                {
                    if (targetIndex > from) targetIndex--;
                    if (targetIndex != from && targetIndex >= 0 && targetIndex <= _files.Count)
                    {
                        _files.Move(from, targetIndex);
                        LstFiles.SelectedItem = dragged;
                    }
                }
                e.Handled = true;
            }
        }

        /// <summary>拖到列表以外的区域 = 从列表移除（对应旧工程"拖出去删除"）</summary>
        private void OnRootDrop(object sender, DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(IndexFormat)) return;
            string dragged = (string)e.Data.GetData(IndexFormat);
            if (dragged != null && _files.Contains(dragged)) _files.Remove(dragged);
            e.Handled = true;
        }

        private void OnListKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Delete) OnRemoveSelected(sender, e);
        }

        private void OnRemoveSelected(object sender, RoutedEventArgs e)
        {
            var sel = LstFiles.SelectedItems.Cast<string>().ToList();
            foreach (string s in sel) _files.Remove(s);
            LblHint.Text = _files.Count + " 个文件";
            LblSelected.Text = DescribeSelection(LstFiles.SelectedItem as string);
        }

        private void OnMoveUp(object sender, RoutedEventArgs e)
        {
            int i = LstFiles.SelectedIndex;
            if (i > 0) { _files.Move(i, i - 1); LstFiles.SelectedIndex = i - 1; }
        }

        private void OnMoveDown(object sender, RoutedEventArgs e)
        {
            int i = LstFiles.SelectedIndex;
            if (i >= 0 && i < _files.Count - 1) { _files.Move(i, i + 1); LstFiles.SelectedIndex = i + 1; }
        }

        private void OnClearAll(object sender, RoutedEventArgs e)
        {
            _files.Clear();
            TxtOutput.Text = "";
            LblHint.Text = "";
            LblSelected.Text = "";
        }

        private void OnClearFailed(object sender, RoutedEventArgs e) { _failed.Clear(); }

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

        // ════════════════ 操作 ════════════════

        private void OnBatchCompress(object sender, RoutedEventArgs e)
        {
            if (_files.Count == 0) { MessageBox.Show("文件列表为空", "提示"); return; }

            var inputs = _files.Where(f => !f.Contains(".mp3")).ToList();
            _core.CurrentState = "批量压缩";
            LblHint.Text = "正在批量压缩 " + inputs.Count + " 个文件…";

            Task.Run(() =>
            {
                _core.BeginJob();
                foreach (string input in inputs)
                {
                    if (_core.LastJobCancelled) break;   // R99：中断后不再处理下一个
                    if (File.Exists(input))
                    {
                        string output = FileHelper.CoverPath(input, "_", true, _core.SuffixToMp4, _core.SuffixToJpg);
                        _core.EditVideo(input, output, true);
                    }
                    else
                    {
                        Dispatcher.BeginInvoke(new Action(() => _failed.Add(input)));
                    }
                }
                _core.EndJob();
                Dispatcher.BeginInvoke(new Action(() =>
                    LblHint.Text = _core.LastJobCancelled ? "批量压缩已中断" : "批量压缩完成"));
            });
        }

        private void OnMergeVideo(object sender, RoutedEventArgs e)
        {
            if (_files.Count == 0) { MessageBox.Show("文件列表为空", "提示"); return; }
            if (string.IsNullOrEmpty(TxtOutput.Text)) { MessageBox.Show("请指定目标文件", "提示"); return; }

            var inputs = _files.ToList();
            string output = TxtOutput.Text;
            _core.CurrentState = "合并视频";
            LblHint.Text = "正在合并视频…";

            Task.Run(() =>
            {
                _core.MergeVideo(inputs, output);
                Dispatcher.BeginInvoke(new Action(() => LblHint.Text = "合并完成：" + output));
            });
        }

        private void OnMergeAudioVideo(object sender, RoutedEventArgs e) { StartMergeAudioVideo(false); }

        private void OnMergeAudioVideo2(object sender, RoutedEventArgs e) { StartMergeAudioVideo(true); }

        private void StartMergeAudioVideo(bool useVideoDuration)
        {
            if (_files.Count == 0) { MessageBox.Show("文件列表为空", "提示"); return; }
            if (string.IsNullOrEmpty(TxtOutput.Text)) { MessageBox.Show("请指定目标文件", "提示"); return; }

            string audio = _files.FirstOrDefault(f => f.Contains(".mp3"));
            if (string.IsNullOrEmpty(audio))
            {
                MessageBox.Show("列表中需要一个 .mp3 音频文件", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var inputs = _files.ToList();
            string output = TxtOutput.Text;
            _core.CurrentState = "合并音视频";

            Task.Run(() =>
            {
                _core.MergeAudioVideo(inputs, audio, output, useVideoDuration);
                Dispatcher.BeginInvoke(new Action(() => LblHint.Text = "音视频合并完成：" + output));
            });
        }
    }
}
