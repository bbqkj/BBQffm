using System.Windows;
using System.Windows.Controls;
using Ffm.Services;

namespace Ffm.Views
{
    public partial class QueueView : UserControl
    {
        private readonly AppCore _core = AppCore.Instance;
        private bool _suppress;

        public QueueView()
        {
            InitializeComponent();

            LstPending.ItemsSource = _core.PendingQueue;
            LstDone.ItemsSource = _core.DoneQueue;

            _core.QueueChanged += OnQueueChanged;

            _suppress = true;
            // 以 AppCore 为准：启动时 App.LoadOptionsIntoCore 已把 CHECKBOX4 读进去，
            // 这里只负责把值摆到界面上（旧版只有队列页读，启动即用会漏）。
            ChkDelayed.IsChecked = _core.DelayedExecute;
            _suppress = false;
        }

        private void OnQueueChanged()
        {
            LblState.Text = "待执行 " + _core.PendingQueue.Count + " 条 · 已完成 " + _core.DoneQueue.Count + " 条";
        }

        /// <summary>
        /// 极简模式：把本页整体缩一档，与压缩裁剪页保持同一套紧凑比例。
        /// 普通模式不做任何覆盖。关掉极简时必须**完全还原**。
        /// </summary>
        public void ApplyCompactMode(bool on)
        {
            foreach (var card in new[] { CardPending, CardDone, CardBar })
            {
                card.Padding = on ? new Thickness(8, 2, 8, 2)
                                  : (card == CardBar ? new Thickness(14, 12, 14, 12)
                                                     : new Thickness(14, 21, 14, 12));
                card.Margin = on ? new Thickness(0, 0, 0, 4) : new Thickness(0, 0, 0, 12);
            }
            foreach (var cap in new[] { CapPending, CapDone })
            {
                cap.FontSize = on ? 11 : 12.5;
                cap.Margin = on ? new Thickness(0, -6, 0, 3) : new Thickness(0, -30, 0, 10);
            }
            BtnRun.MinWidth = on ? 52 : 90;
            BtnClearQueue.MinWidth = on ? 38 : 70;
            // 底栏按钮：极简下压扁、字号小一档（二·1：10 → 9、高度 22 → 20）
            foreach (var b in new[] { BtnRun, BtnClearQueue })
            {
                b.Height = on ? 20 : double.NaN;
                b.MinHeight = on ? 0 : 30;
                b.FontSize = on ? 9 : (double)FindResource("FontSizeNormal");
                b.Padding = on ? new Thickness(6, 0, 6, 0) : new Thickness(14, 7, 14, 7);
            }
            // 二·1：「延迟执行」勾选框文字同步缩一档（10 → 9）
            ChkDelayed.FontSize = on ? 9 : (double)FindResource("FontSizeNormal");
        }

        private void OnDelayedChanged(object sender, RoutedEventArgs e)
        {
            if (_suppress) return;
            bool on = ChkDelayed.IsChecked == true;
            _core.DelayedExecute = on;
            AppSettings.Set("CHECKBOX4", on);

            // 旧版语义没变：定时器从开机就在跑，但**开关默认是关的** —— 只勾这个勾选框
            // 任务只会躺在待执行里。说清楚，别让用户以为勾了就会自动跑。
            if (on && !_core.IsQueueRunning)
                LblState.Text = "已勾选延迟执行：任务只会入队，点「开始执行」后才会处理";
        }

        /// <summary>
        /// 「开始执行 / 暂停执行」按钮 —— 旧版 `button20_Click`(Form1.cs:481) 的**纯开关**语义：
        /// 它只切换按钮文字，一行其它逻辑都没有。真正的执行体是构造里
        /// `InitializeScheduler()` 起的常驻 100ms 定时器（`ExecuteTask`），
        /// 每个周期自己看这个开关状态，开了才干活。
        /// 所以：不判空、不弹窗、不在这里执行任何命令、连点也只是反复设同一个值（幂等）。
        /// </summary>
        private void OnRunPause(object sender, RoutedEventArgs e)
        {
            if (_core.IsQueueRunning)
            {
                _core.PauseQueue();
                BtnRun.Content = "开始执行";
                LblState.Text = "已暂停";
                return;
            }

            _core.StartQueue();
            BtnRun.Content = "暂停执行";
            LblState.Text = "队列运行中（自动扫描待执行）…";
        }

        private void OnClear(object sender, RoutedEventArgs e)
        {
            if (_core.IsQueueRunning) _core.PauseQueue();
            _core.ClearQueue();
            BtnRun.Content = "开始执行";
            LblState.Text = "";
        }
    }
}
