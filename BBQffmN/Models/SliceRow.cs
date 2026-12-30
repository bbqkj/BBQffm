using System.ComponentModel;
using System.Windows;

namespace Ffm.Models
{
    /// <summary>
    /// 截点列表里的一行 —— 一个片段（起点 + 终点）。
    /// 旧工程把截点铺成平铺列表，靠「每两项之间画一条线」来暗示配对；
    /// 这里改成成对同行，起点 / 终点左右并排，一眼就能看出哪两点是一段。
    /// <para>
    /// 起点 / 终点各自可以被单独选中（<see cref="StartSelected"/> / <see cref="EndSelected"/>），
    /// 选中后该格高亮、并在格子里浮出一个只删这一个点的 ✕。
    /// 时间轴的行程里会**就地改**这两个值（借用时间轴游标编辑），所以这里必须实现
    /// <see cref="INotifyPropertyChanged"/> —— 否则回写只改了字段、界面上的时间文本不会刷新。
    /// </para>
    /// </summary>
    public class SliceRow : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        private void Raise(string name)
        {
            PropertyChangedEventHandler h = PropertyChanged;
            if (h != null) h(this, new PropertyChangedEventArgs(name));
        }

        /// <summary>第几段，从 1 开始</summary>
        public int Index { get; set; }

        private string _start;

        /// <summary>起点时间文本</summary>
        public string Start
        {
            get { return _start; }
            set
            {
                if (_start == value) return;
                _start = value;
                Raise("Start");
            }
        }

        private string _end;

        /// <summary>终点时间文本；为空表示这一段的终点还没添加</summary>
        public string End
        {
            get { return _end; }
            set
            {
                if (_end == value) return;
                _end = value;
                Raise("End");
                // 终点一改，「是否成对」就跟着变，派生出来的几个显示属性都要通知
                Raise("IsComplete");
                Raise("EndText");
                Raise("RowOpacity");
                Raise("DelTip");
            }
        }

        /// <summary>是否已配成一段</summary>
        public bool IsComplete { get { return !string.IsNullOrEmpty(End); } }

        /// <summary>序号（补零）</summary>
        public string IndexText { get { return Index.ToString("00"); } }

        /// <summary>终点显示文本，未配对时给出提示</summary>
        public string EndText { get { return IsComplete ? End : "待配对"; } }

        /// <summary>起点在截点列表里的索引（0 基），「定点删除」要按索引删</summary>
        public int StartPointIndex { get; set; }

        /// <summary>终点在截点列表里的索引；未配对的行是 -1</summary>
        public int EndPointIndex { get; set; } = -1;

        /// <summary>落单的行整体弱化，避免和成对的行抢注意力</summary>
        public double RowOpacity { get { return IsComplete ? 1.0 : 0.62; } }

        // ── 单点选中（起点 / 终点各一份状态）────────────────────────────
        //
        // 选中 ≠ 行选中：ListBox 的 SelectedItem 仍按「一段一行」选，这里管的是行内**哪一格**。
        // 时间轴借用期间只会有一格处于选中态（切换格子时由代码保证前一个被清掉）。

        private bool _startSelected;

        /// <summary>本行的起点格是否处于选中态（高亮 + 浮出 ✕）</summary>
        public bool StartSelected
        {
            get { return _startSelected; }
            set
            {
                if (_startSelected == value) return;
                _startSelected = value;
                Raise("StartSelected");
                Raise("StartDelVis");
            }
        }

        private bool _endSelected;

        /// <summary>本行的终点格是否处于选中态（高亮 + 浮出 ✕）</summary>
        public bool EndSelected
        {
            get { return _endSelected; }
            set
            {
                if (_endSelected == value) return;
                _endSelected = value;
                Raise("EndSelected");
                Raise("EndDelVis");
            }
        }

        /// <summary>起点格里那个「只删这个点」的 ✕ 是否浮出</summary>
        public Visibility StartDelVis
        {
            get { return _startSelected ? Visibility.Visible : Visibility.Collapsed; }
        }

        /// <summary>终点格里那个「只删这个点」的 ✕ 是否浮出</summary>
        public Visibility EndDelVis
        {
            get { return _endSelected ? Visibility.Visible : Visibility.Collapsed; }
        }

        // 每行元素给唯一的 AutomationId：同 id 的元素 UIA 只能摸到第一个，
        // 想驱动「第 3 行」就必须能区分。
        public string StartId { get { return "SliceStart" + Index.ToString("00"); } }
        public string EndId { get { return "SliceEnd" + Index.ToString("00"); } }
        public string DelId { get { return "SliceDel" + Index.ToString("00"); } }
        public string StartDelId { get { return "SliceStartDel" + Index.ToString("00"); } }
        public string EndDelId { get { return "SliceEndDel" + Index.ToString("00"); } }

        /// <summary>删除按钮的提示语：成对的行删一段，落单的行删一个点</summary>
        public string DelTip
        {
            get { return IsComplete ? "删除这一段（起点 + 终点一起删）" : "删除这个截点"; }
        }
    }
}
