using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Ffm.Controls
{
    /// <summary>
    /// 输入框的「悬浮提示」策略（用户要求，两个模式通用）：
    ///   · 未聚焦时悬浮 → 显示 <see cref="TipProperty"/> 里填的**提示说明**；
    ///   · 聚焦时悬浮   → 改为显示**输入框当前内容**（方便看全被截断的长路径 / URL）。
    ///
    /// 用法：把原本写在 <c>ToolTip="..."</c> 的文案改写成 <c>c:Hint.Tip="..."</c>，
    /// 其余交给这个附加属性；不改的控件行为不变。
    /// </summary>
    public static class Hint
    {
        public static readonly DependencyProperty TipProperty =
            DependencyProperty.RegisterAttached("Tip", typeof(string), typeof(Hint),
                new PropertyMetadata(null, OnTipChanged));

        public static string GetTip(DependencyObject d) { return (string)d.GetValue(TipProperty); }
        public static void SetTip(DependencyObject d, string value) { d.SetValue(TipProperty, value); }

        private static void OnTipChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var box = d as TextBoxBase;
            if (box == null) return;

            box.GotKeyboardFocus -= OnGotFocus;
            box.LostKeyboardFocus -= OnLostFocus;
            box.TextChanged -= OnTextChanged;

            box.GotKeyboardFocus += OnGotFocus;
            box.LostKeyboardFocus += OnLostFocus;
            box.TextChanged += OnTextChanged;

            box.ToolTip = e.NewValue;
        }

        /// <summary>取控件当前文本（TextBox 与 NumberBox 都能取到）。</summary>
        private static string CurrentText(object sender)
        {
            var tb = sender as TextBox;
            if (tb != null) return tb.Text;
            var nb = sender as NumberBox;
            if (nb != null) return nb.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return null;
        }

        private static void OnGotFocus(object sender, RoutedEventArgs e)
        {
            var box = (TextBoxBase)sender;
            // 聚焦后悬浮显示自己的内容；空内容就退回提示，免得悬浮框空着什么都没有
            string text = CurrentText(sender);
            box.ToolTip = string.IsNullOrEmpty(text) ? GetTip(box) : text;
        }

        private static void OnLostFocus(object sender, RoutedEventArgs e)
        {
            var box = (TextBoxBase)sender;
            box.ToolTip = GetTip(box);
        }

        private static void OnTextChanged(object sender, TextChangedEventArgs e)
        {
            var box = (TextBoxBase)sender;
            if (!box.IsKeyboardFocusWithin) return;
            string text = CurrentText(sender);
            box.ToolTip = string.IsNullOrEmpty(text) ? GetTip(box) : text;
        }
    }
}
