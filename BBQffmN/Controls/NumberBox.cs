using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Ffm.Controls
{
    /// <summary>
    /// 轻量数字输入框（替代 WinForms 的 NumericUpDown）：
    /// 支持最小值 / 最大值 / 步长 / 小数位，并允许直接键入。
    /// </summary>
    public class NumberBox : Control
    {
        private TextBox _input;
        private RepeatButton _up;
        private RepeatButton _down;
        private bool _updating;

        public static readonly DependencyProperty ValueProperty =
            DependencyProperty.Register(nameof(Value), typeof(double), typeof(NumberBox),
                new FrameworkPropertyMetadata(0d,
                    FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnValueChanged, CoerceValue));

        public static readonly DependencyProperty MinimumProperty =
            DependencyProperty.Register(nameof(Minimum), typeof(double), typeof(NumberBox),
                new PropertyMetadata(double.MinValue));

        public static readonly DependencyProperty MaximumProperty =
            DependencyProperty.Register(nameof(Maximum), typeof(double), typeof(NumberBox),
                new PropertyMetadata(double.MaxValue));

        public static readonly DependencyProperty IncrementProperty =
            DependencyProperty.Register(nameof(Increment), typeof(double), typeof(NumberBox),
                new PropertyMetadata(1d));

        /// <summary>-1 表示自动按值决定小数位</summary>
        public static readonly DependencyProperty DecimalPlacesProperty =
            DependencyProperty.Register(nameof(DecimalPlaces), typeof(int), typeof(NumberBox),
                new PropertyMetadata(-1, OnFormatRelatedChanged));

        public static readonly DependencyProperty TextAlignmentProperty =
            DependencyProperty.Register(nameof(TextAlignment), typeof(TextAlignment), typeof(NumberBox),
                new PropertyMetadata(TextAlignment.Center));

        /// <summary>值变化事件（用户交互或代码赋值都会触发）</summary>
        public static readonly RoutedEvent ValueChangedEvent =
            EventManager.RegisterRoutedEvent(nameof(ValueChanged), RoutingStrategy.Bubble,
                typeof(RoutedPropertyChangedEventHandler<double>), typeof(NumberBox));

        public event RoutedPropertyChangedEventHandler<double> ValueChanged
        {
            add { AddHandler(ValueChangedEvent, value); }
            remove { RemoveHandler(ValueChangedEvent, value); }
        }

        public double Value
        {
            get { return (double)GetValue(ValueProperty); }
            set { SetValue(ValueProperty, value); }
        }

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

        public double Increment
        {
            get { return (double)GetValue(IncrementProperty); }
            set { SetValue(IncrementProperty, value); }
        }

        public int DecimalPlaces
        {
            get { return (int)GetValue(DecimalPlacesProperty); }
            set { SetValue(DecimalPlacesProperty, value); }
        }

        public TextAlignment TextAlignment
        {
            get { return (TextAlignment)GetValue(TextAlignmentProperty); }
            set { SetValue(TextAlignmentProperty, value); }
        }

        /// <summary>
        /// 提示说明（与 <see cref="Hint.TipProperty"/> 同义，但 NumberBox 的内部输入框在模板里，
        /// 所以在这里自己处理：未聚焦悬浮显示提示，聚焦后悬浮显示当前数值）。
        /// </summary>
        public static readonly DependencyProperty HintProperty =
            DependencyProperty.Register(nameof(Hint), typeof(string), typeof(NumberBox),
                new PropertyMetadata(null, OnHintChanged));

        public string Hint
        {
            get { return (string)GetValue(HintProperty); }
            set { SetValue(HintProperty, value); }
        }

        private static void OnHintChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var box = (NumberBox)d;
            box.ToolTip = e.NewValue;
            box.RefreshHint();
        }

        /// <summary>按当前焦点状态刷新 ToolTip：聚焦显示内容，否则显示提示</summary>
        internal void RefreshHint()
        {
            string hint = Hint;
            if (IsKeyboardFocusWithin)
                ToolTip = string.IsNullOrEmpty(_lastText) ? hint : _lastText;
            else
                ToolTip = hint;
        }

        /// <summary>内部输入框最近一次显示的文本（用于聚焦时悬浮显示内容）</summary>
        private string _lastText;

        private static object CoerceValue(DependencyObject d, object baseValue)
        {
            var box = (NumberBox)d;
            double v = (double)baseValue;
            double min = box.Minimum, max = box.Maximum;
            if (min > max) { double t = min; min = max; max = t; }
            if (double.IsNaN(v)) v = min;
            if (v < min) v = min;
            if (v > max) v = max;
            return v;
        }

        private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var box = (NumberBox)d;
            box.SyncText();
            box.RaiseEvent(new RoutedPropertyChangedEventArgs<double>((double)e.OldValue, (double)e.NewValue, ValueChangedEvent));
        }

        private static void OnFormatRelatedChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            ((NumberBox)d).SyncText();
        }

        public override void OnApplyTemplate()
        {
            base.OnApplyTemplate();

            if (_up != null) { _up.Click -= OnUp; _down.Click -= OnDown; }
            if (_input != null) { _input.LostFocus -= OnInputCommit; _input.KeyDown -= OnInputKey; }

            _input = GetTemplateChild("PART_Input") as TextBox;
            _up = GetTemplateChild("PART_Up") as RepeatButton;
            _down = GetTemplateChild("PART_Down") as RepeatButton;

            if (_up != null) _up.Click += OnUp;
            if (_down != null) _down.Click += OnDown;
            if (_input != null)
            {
                _input.LostFocus -= OnInputCommit;
                _input.KeyDown -= OnInputKey;
                _input.GotKeyboardFocus -= OnInnerGotFocus;
                _input.LostKeyboardFocus -= OnInnerLostFocus;
                _input.LostFocus += OnInputCommit;
                _input.KeyDown += OnInputKey;
                _input.GotKeyboardFocus += OnInnerGotFocus;
                _input.LostKeyboardFocus += OnInnerLostFocus;
                _input.TextAlignment = TextAlignment;
            }

            SyncText();
        }

        private void OnInnerGotFocus(object sender, RoutedEventArgs e) { RefreshHint(); }
        private void OnInnerLostFocus(object sender, RoutedEventArgs e) { RefreshHint(); }

        /// <summary>鼠标滚轮调值：向上 +Increment、向下 -Increment（受 Minimum / Maximum 约束）</summary>
        protected override void OnMouseWheel(System.Windows.Input.MouseWheelEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!IsEnabled) return;
            if (e.Delta == 0) return;
            Step(e.Delta > 0 ? +1 : -1);
            e.Handled = true;
        }

        private void OnUp(object sender, RoutedEventArgs e) { Step(+1); }
        private void OnDown(object sender, RoutedEventArgs e) { Step(-1); }

        private void Step(int dir)
        {
            double inc = Increment == 0 ? 1 : Increment;
            Value = Value + dir * inc;
        }

        private void OnInputKey(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Enter)
            {
                CommitText();
                e.Handled = true;
            }
            else if (e.Key == System.Windows.Input.Key.Up)
            {
                Step(+1); e.Handled = true;
            }
            else if (e.Key == System.Windows.Input.Key.Down)
            {
                Step(-1); e.Handled = true;
            }
        }

        private void OnInputCommit(object sender, RoutedEventArgs e) { CommitText(); }

        private void CommitText()
        {
            if (_input == null || _updating) return;
            double v;
            if (double.TryParse(_input.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v)
                || double.TryParse(_input.Text.Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out v))
            {
                Value = v;
            }
            SyncText();
        }

        private void SyncText()
        {
            if (_input == null) return;
            _updating = true;
            _input.Text = FormatValue(Value);
            _updating = false;
            _lastText = _input.Text;
            RefreshHint();
        }

        private string FormatValue(double v)
        {
            if (DecimalPlaces >= 0)
                return v.ToString("F" + DecimalPlaces, CultureInfo.InvariantCulture);
            return Math.Abs(v - Math.Round(v)) < 1e-9
                ? ((long)Math.Round(v)).ToString(CultureInfo.InvariantCulture)
                : v.ToString("0.###", CultureInfo.InvariantCulture);
        }
    }
}
