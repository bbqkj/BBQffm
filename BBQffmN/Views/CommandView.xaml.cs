using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Ffm.Services;

namespace Ffm.Views
{
    public partial class CommandView : UserControl
    {
        private readonly AppCore _core = AppCore.Instance;
        private readonly ObservableCollection<string> _cache = new ObservableCollection<string>();

        public CommandView()
        {
            InitializeComponent();
            LstCache.ItemsSource = _cache;
            LoadCache();
            RefreshCacheButton();
        }

        /// <summary>
        /// 极简模式（R47 二·1）：把本页整体缩一档，套用压缩剪辑页同一套紧凑档。
        /// 普通模式不做任何覆盖，关掉极简时**完全还原** XAML 里的普通档值。
        /// </summary>
        public void ApplyCompactMode(bool on)
        {
            CardCmd.Padding = on ? new Thickness(8, 4, 8, 4) : new Thickness(14, 12, 14, 12);
            CardCmd.Margin = on ? new Thickness(0, 0, 0, 2) : new Thickness(0, 0, 0, 12);
            CardCache.Padding = on ? new Thickness(8, 4, 8, 4) : new Thickness(14, 12, 14, 12);
            CardCache.Margin = on ? new Thickness(0, 0, 0, 2) : new Thickness(0, 0, 0, 10);

            foreach (var ttl in new[] { TtlCmd, TtlCache })
            {
                ttl.FontSize = on ? 11 : 13;
                ttl.Margin = on ? new Thickness(0, 0, 0, 5) : new Thickness(0, 0, 0, 10);
            }

            // 命令输入框：25 高（字号 XAML 里就是 12，两种模式一致）
            CmbCmd.Height = on ? 25 : double.NaN;
            CmbCmd.MinHeight = on ? 0 : 30;

            foreach (var b in new[] { BtnCache, BtnRun, BtnDeleteSelected })
            {
                b.Height = on ? 24 : double.NaN;
                b.MinHeight = on ? 26 : 30;
                b.FontSize = on ? 11 : (double)FindResource("FontSizeNormal");
                b.Padding = on ? new Thickness(8, 0, 8, 0) : new Thickness(14, 7, 14, 7);
            }

            // 已缓存命令列表：12.5 → 11
            LstCache.FontSize = on ? 11 : (double)FindResource("FontSizeNormal");
        }

        // ════════════════ 缓存读写（注册表 COMBOBOX2，与旧版兼容） ════════════════

        private void LoadCache()
        {
            string raw = AppSettings.GetString("COMBOBOX2");
            if (!string.IsNullOrEmpty(raw))
            {
                try
                {
                    var list = JsonSerializer.Deserialize<List<string>>(raw);
                    if (list != null)
                        foreach (string s in list) _cache.Add(s);
                }
                catch { }
            }
            CmbCmd.ItemsSource = _cache;
        }

        private void SaveCache()
        {
            try
            {
                AppSettings.Set("COMBOBOX2", JsonSerializer.Serialize(new List<string>(_cache)));
            }
            catch { }
        }

        private void OnPick(object sender, SelectionChangedEventArgs e)
        {
            RefreshCacheButton();
        }

        private void RefreshCacheButton()
        {
            string text = (CmbCmd.Text ?? "").Trim();
            BtnCache.IsEnabled = text.Length > 0;
            BtnCache.Content = _cache.Contains(text) ? "删除" : "缓存";
        }

        private void OnCacheOrDelete(object sender, RoutedEventArgs e)
        {
            string text = (CmbCmd.Text ?? "").Trim();
            if (text.Length == 0) return;

            if (_cache.Contains(text))
            {
                _cache.Remove(text);
                LblHint.Text = "已从缓存删除";
            }
            else
            {
                _cache.Add(text);
                LblHint.Text = "已加入缓存";
            }

            SaveCache();
            CmbCmd.ItemsSource = null;
            CmbCmd.ItemsSource = _cache;
            CmbCmd.Text = text;
            RefreshCacheButton();
        }

        private void OnDeleteSelected(object sender, RoutedEventArgs e)
        {
            string sel = LstCache.SelectedItem as string;
            if (sel == null) return;
            _cache.Remove(sel);
            SaveCache();
            RefreshCacheButton();
            LblHint.Text = "已删除缓存命令";
        }

        private void OnListDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            string sel = LstCache.SelectedItem as string;
            if (sel != null) CmbCmd.Text = sel;
        }

        // ════════════════ 执行 ════════════════

        private void OnRun(object sender, RoutedEventArgs e)
        {
            string cmd = (CmbCmd.Text ?? "").Trim();
            if (cmd.Length == 0)
            {
                MessageBox.Show("请输入要执行的命令", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            if (!_core.Ffmpeg.ToolsAvailable)
            {
                MessageBox.Show("未找到 ffmpeg.exe / ffprobe.exe，请确认它们与主程序在同一目录。",
                    "提示", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            _core.CurrentState = "自定义命令";
            LblHint.Text = "正在执行…";

            Task.Run(() =>
            {
                try
                {
                    _core.Execute(cmd);
                    Dispatcher.BeginInvoke(new Action(() => LblHint.Text = "执行完成"));
                }
                catch (Exception ex)
                {
                    Dispatcher.BeginInvoke(new Action(() => LblHint.Text = "执行失败：" + ex.Message));
                }
            });
        }
    }
}
