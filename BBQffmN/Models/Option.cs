namespace Ffm.Models
{
    /// <summary>下拉框选项（显示文本 + 取值）</summary>
    public class Option
    {
        public string Label { get; set; }
        public object Value { get; set; }

        public Option() { }

        public Option(string label, object value)
        {
            Label = label;
            Value = value;
        }

        public override string ToString() { return Label; }
    }
}
