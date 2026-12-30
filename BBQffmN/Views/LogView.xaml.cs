using System.Windows;
using System.Windows.Controls;
using Ffm.Services;

namespace Ffm.Views
{
    public partial class LogView : UserControl
    {
        private readonly AppCore _core = AppCore.Instance;
        private const int MaxChars = 300_000;

        public LogView()
        {
            InitializeComponent();
            _core.LogAppended += OnLogAppended;
            LblFile.Text = "日志文件：" + _core.LogFilePath;

            // 旧版是启动时把日志文件读进面板（Form1 构造里 GetLog → textBox9）。
            // 新版页面懒加载，改成"首次进入日志页自动读一次"，观感与旧版一致，也不用程序一启动就碰磁盘。
            LoadExistingLog();
        }

        /// <summary>
        /// 极简模式（R47 二·1）：把本页整体缩一档，套用压缩剪辑页同一套紧凑档。
        /// 普通模式不做任何覆盖，关掉极简时**完全还原** XAML 里的普通档值。
        /// </summary>
        public void ApplyCompactMode(bool on)
        {
            CardBar.Padding = on ? new Thickness(8, 4, 8, 4) : new Thickness(14, 12, 14, 12);
            CardBar.Margin = on ? new Thickness(0, 0, 0, 2) : new Thickness(0, 0, 0, 10);
            // 日志框卡：内边距固定 1（给只读框留一圈描边），只收卡片间距
            CardLog.Margin = on ? new Thickness(0, 0, 0, 2) : new Thickness(0, 0, 0, 10);

            TtlLog.FontSize = on ? 11 : 13;
            ChkFollow.FontSize = on ? 11 : (double)FindResource("FontSizeNormal");

            foreach (var b in new[] { BtnLoadFile, BtnClearPanel, BtnDeleteFile })
            {
                b.Height = on ? 24 : double.NaN;
                b.MinHeight = on ? 26 : 30;
                b.FontSize = on ? 11 : (double)FindResource("FontSizeNormal");
                b.Padding = on ? new Thickness(8, 0, 8, 0) : new Thickness(14, 7, 14, 7);
            }

            // 日志正文：12 → 11，内边距同步收到 6,4（普通档 XAML 里是 12 / 10,8）
            TxtLog.FontSize = on ? 11 : 12;
            TxtLog.Padding = on ? new Thickness(6, 4, 6, 4) : new Thickness(10, 8, 10, 8);
        }

        /// <summary>把盘上历史 + 本次会话没落盘的部分合起来显示（面板已有内容时不覆盖）</summary>
        private void LoadExistingLog()
        {
            if (TxtLog.Text.Length > 0) return;

            // R94：日志页是懒加载的，页面建出来之前写的日志只落在 AppCore 的内存缓冲里
            //       （LogAppended 没订阅者），只读文件会把这些行漏掉。
            // R96：日志默认**实时落盘**，所以文件里已经包含本次会话的行；先读文件拿历史，
            //       再补上没进文件的（落盘被关掉 / 中途才打开时缓冲里才有剩余）。
            string file = _core.ReadLogFile();
            string mem = _core.LogText;
            string content;
            if (string.IsNullOrEmpty(mem)) content = file;
            else if (string.IsNullOrEmpty(file)) content = mem;
            else if (file.EndsWith(mem, System.StringComparison.Ordinal)) content = file;   // 本次会话已全部落盘
            else content = file + mem;                                                     // 落盘关着 / 开得晚
            if (string.IsNullOrEmpty(content)) return;

            // 文件上限 1.5MB，面板只留末尾（与 OnLogAppended 的裁剪同量级）
            if (content.Length > MaxChars)
                content = content.Substring(content.Length - MaxChars);

            TxtLog.Text = content;
            // 刚设完 Text 时布局还没更新，立刻 ScrollToEnd 只能滚到一半（本次会话的
            // 画质评估行会被截在框底外，看着像「没打印」）。等布局好了再滚一次。
            if (ChkFollow.IsChecked == true) ScrollToEndDeferred();
        }

        /// <summary>等布局更新完再滚到底（Text 刚赋值时 ScrollToEnd 会滚不到位）</summary>
        private void ScrollToEndDeferred()
        {
            Dispatcher.BeginInvoke(new System.Action(() => TxtLog.ScrollToEnd()),
                System.Windows.Threading.DispatcherPriority.Background);
        }

        private void OnLogAppended(string text)
        {
            if (text == null)
            {
                TxtLog.Clear();
                return;
            }

            if (TxtLog.Text.Length > MaxChars)
                TxtLog.Text = TxtLog.Text.Substring(TxtLog.Text.Length - MaxChars / 2);

            TxtLog.AppendText(text);
            if (TxtLog.Text.Length > MaxChars)
                TxtLog.Text = TxtLog.Text.Substring(TxtLog.Text.Length - MaxChars / 2);

            if (ChkFollow.IsChecked == true) TxtLog.ScrollToEnd();
        }

        private void OnLoadFile(object sender, RoutedEventArgs e)
        {
            string content = _core.ReadLogFile();
            TxtLog.Text = string.IsNullOrEmpty(content) ? "（日志文件为空或不存在）" : content;
            if (ChkFollow.IsChecked == true) ScrollToEndDeferred();
        }

        private void OnClearPanel(object sender, RoutedEventArgs e)
        {
            _core.ClearLogBuffer();
            TxtLog.Clear();
        }

        private void OnDeleteFile(object sender, RoutedEventArgs e)
        {
            var r = MessageBox.Show("确定删除日志文件？\r\n" + _core.LogFilePath,
                "确认", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
            if (r != MessageBoxResult.OK) return;

            _core.DeleteLogFile();
            LblFile.Text = "日志文件已删除：" + _core.LogFilePath;
        }
    }
}
