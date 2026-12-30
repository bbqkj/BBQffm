using System;
using System.Collections.Generic;
using System.Windows.Input;

namespace Ffm.Services
{
    /// <summary>可配置的快捷键动作</summary>
    public enum HotkeyAction
    {
        /// <summary>游标微调：上一帧</summary>
        PrevFrame = 0,

        /// <summary>游标微调：下一帧</summary>
        NextFrame = 1,

        /// <summary>吸附跳转：上一段</summary>
        JumpPrev = 2,

        /// <summary>吸附跳转：下一段</summary>
        JumpNext = 3,

        /// <summary>把当前起点时间记为一个截点</summary>
        AddSlice = 4
    }

    /// <summary>
    /// 全局快捷键表：动作 → 键位。
    /// 默认值与重构前的硬编码行为完全一致；改动即时写注册表（HKCU\ffmSettings）并广播 Changed。
    /// 只支持单键绑定；Shift 是「一次 10 帧」的内置加速键，不参与绑定。
    /// </summary>
    public static class Hotkeys
    {
        /// <summary>全部可配置动作（界面按这个顺序排列）</summary>
        public static readonly HotkeyAction[] All =
        {
            HotkeyAction.PrevFrame, HotkeyAction.NextFrame,
            HotkeyAction.JumpPrev,  HotkeyAction.JumpNext,
            HotkeyAction.AddSlice
        };

        private static readonly Dictionary<HotkeyAction, string> RegNames = new Dictionary<HotkeyAction, string>
        {
            { HotkeyAction.PrevFrame, "HOTKEY_PREVFRAME" },
            { HotkeyAction.NextFrame, "HOTKEY_NEXTFRAME" },
            { HotkeyAction.JumpPrev,  "HOTKEY_JUMPPREV"  },
            { HotkeyAction.JumpNext,  "HOTKEY_JUMPNEXT"  },
            { HotkeyAction.AddSlice,  "HOTKEY_ADDSLICE"  },
        };

        private static readonly Dictionary<HotkeyAction, Key> DefaultKeys = new Dictionary<HotkeyAction, Key>
        {
            { HotkeyAction.PrevFrame, Key.Left     },
            { HotkeyAction.NextFrame, Key.Right    },
            { HotkeyAction.JumpPrev,  Key.PageUp   },
            { HotkeyAction.JumpNext,  Key.PageDown },
            { HotkeyAction.AddSlice,  Key.I        },
        };

        private static readonly Dictionary<HotkeyAction, string> Labels = new Dictionary<HotkeyAction, string>
        {
            { HotkeyAction.PrevFrame, "游标微调 · 上一帧" },
            { HotkeyAction.NextFrame, "游标微调 · 下一帧" },
            { HotkeyAction.JumpPrev,  "吸附跳转 · 上一段" },
            { HotkeyAction.JumpNext,  "吸附跳转 · 下一段" },
            { HotkeyAction.AddSlice,  "记一个截点"        },
        };

        private static readonly Dictionary<HotkeyAction, string> Hints = new Dictionary<HotkeyAction, string>
        {
            { HotkeyAction.PrevFrame, "所选游标往前一帧（Shift 同时按住 = 10 帧）" },
            { HotkeyAction.NextFrame, "所选游标往后一帧（Shift 同时按住 = 10 帧）" },
            { HotkeyAction.JumpPrev,  "按当前吸附间隔往前跨一段（关键帧 / 转场）"  },
            { HotkeyAction.JumpNext,  "按当前吸附间隔往后跨一段（关键帧 / 转场）"  },
            { HotkeyAction.AddSlice,  "把当前起点时间加入右侧截点列表"            },
        };

        private static readonly Dictionary<HotkeyAction, Key> Current = new Dictionary<HotkeyAction, Key>();
        private static bool _loaded;

        /// <summary>任一键位变化后触发（界面据此刷新提示文案）</summary>
        public static event Action Changed;

        /// <summary>从注册表读取全部键位；缺失或非法则回落到默认值</summary>
        public static void Load()
        {
            Current.Clear();
            foreach (HotkeyAction a in All)
            {
                Key k = DefaultKeys[a];
                string s = AppSettings.GetString(RegNames[a]);
                Key parsed;
                if (!string.IsNullOrEmpty(s)
                    && Enum.TryParse(s, out parsed)
                    && parsed != Key.None
                    && !IsModifierKey(parsed))
                {
                    k = parsed;
                }
                Current[a] = k;
            }
            _loaded = true;
        }

        private static void EnsureLoaded()
        {
            if (!_loaded) Load();
        }

        public static Key Get(HotkeyAction a)
        {
            EnsureLoaded();
            Key k;
            return Current.TryGetValue(a, out k) ? k : DefaultKeys[a];
        }

        /// <summary>该动作的出厂键位</summary>
        public static Key DefaultOf(HotkeyAction a) { return DefaultKeys[a]; }

        /// <summary>中文名</summary>
        public static string Label(HotkeyAction a)
        {
            string s;
            return Labels.TryGetValue(a, out s) ? s : a.ToString();
        }

        /// <summary>用途说明</summary>
        public static string Hint(HotkeyAction a)
        {
            string s;
            return Hints.TryGetValue(a, out s) ? s : "";
        }

        /// <summary>当前键位是否还是默认值</summary>
        public static bool IsDefault(HotkeyAction a) { return Get(a) == DefaultKeys[a]; }

        /// <summary>是否已有任何一项被改过</summary>
        public static bool AnyCustom
        {
            get
            {
                foreach (HotkeyAction a in All) if (!IsDefault(a)) return true;
                return false;
            }
        }

        /// <summary>设置键位：写注册表（等于默认值时不占注册表）并广播</summary>
        public static void Set(HotkeyAction a, Key k)
        {
            EnsureLoaded();
            Current[a] = k;

            if (k == DefaultKeys[a]) AppSettings.Delete(RegNames[a]);
            else AppSettings.Set(RegNames[a], k.ToString());

            RaiseChanged();
        }

        /// <summary>全部恢复默认</summary>
        public static void ResetAll()
        {
            EnsureLoaded();
            foreach (HotkeyAction a in All)
            {
                Current[a] = DefaultKeys[a];
                AppSettings.Delete(RegNames[a]);
            }
            RaiseChanged();
        }

        private static void RaiseChanged()
        {
            Action h = Changed;
            if (h != null) h();
        }

        /// <summary>该键当前被哪个动作占用（忽略 exclude），没有则返回 null</summary>
        public static HotkeyAction? FindOwner(Key k, HotkeyAction exclude)
        {
            EnsureLoaded();
            foreach (HotkeyAction a in All)
            {
                if (a == exclude) continue;
                if (Get(a) == k) return a;
            }
            return null;
        }

        /// <summary>按键是否由本表接管；是则输出对应动作</summary>
        public static bool Match(Key k, out HotkeyAction action)
        {
            EnsureLoaded();
            foreach (HotkeyAction a in All)
            {
                if (Get(a) == k) { action = a; return true; }
            }
            action = HotkeyAction.PrevFrame;
            return false;
        }

        /// <summary>
        /// 取事件的规范化键值。Alt 组合键在 WPF 里是 Key.System，真正的键在 SystemKey；
        /// 中文输入法挂着时字母键可能变成 Key.ImeProcessed，同样要还原。
        /// </summary>
        public static Key Normalize(KeyEventArgs e)
        {
            if (e == null) return Key.None;
            if (e.Key == Key.System) return e.SystemKey;
            if (e.Key == Key.ImeProcessed)
            {
                Key real = e.SystemKey;
                if (real != Key.None && real != Key.ImeProcessed) return real;
            }
            return e.Key;
        }

        /// <summary>是否只是修饰键（捕获改键时要跳过，等真正的键）</summary>
        public static bool IsModifierKey(Key k)
        {
            return k == Key.LeftShift || k == Key.RightShift
                || k == Key.LeftCtrl || k == Key.RightCtrl
                || k == Key.LeftAlt || k == Key.RightAlt
                || k == Key.System || k == Key.ImeProcessed
                || k == Key.None || k == Key.DeadCharProcessed;
        }

        /// <summary>键位显示名：← / → / PgUp / PgDn / I …</summary>
        public static string KeyText(Key k)
        {
            switch (k)
            {
                case Key.None: return "（未设置）";
                case Key.Left: return "←";
                case Key.Right: return "→";
                case Key.Up: return "↑";
                case Key.Down: return "↓";
                case Key.PageUp: return "PgUp";
                case Key.PageDown: return "PgDn";
                case Key.Home: return "Home";
                case Key.End: return "End";
                case Key.Insert: return "Ins";
                case Key.Delete: return "Del";
                case Key.Back: return "Backspace";
                case Key.Space: return "空格";
                case Key.Enter: return "Enter";
                case Key.Tab: return "Tab";
                case Key.Escape: return "Esc";
                case Key.OemComma: return ",";
                case Key.OemPeriod: return ".";
                case Key.OemMinus: return "-";
                case Key.OemPlus: return "=";
                case Key.OemQuestion: return "/";
                case Key.OemSemicolon: return ";";
                case Key.OemQuotes: return "'";
                case Key.OemOpenBrackets: return "[";
                case Key.OemCloseBrackets: return "]";
                case Key.OemPipe: return "\\";
                case Key.OemTilde: return "`";
            }

            if (k >= Key.A && k <= Key.Z) return k.ToString();
            if (k >= Key.D0 && k <= Key.D9) return ((char)('0' + (k - Key.D0))).ToString();
            if (k >= Key.NumPad0 && k <= Key.NumPad9) return "小键盘" + (k - Key.NumPad0);
            if (k >= Key.F1 && k <= Key.F12) return k.ToString();
            return k.ToString();
        }
    }
}
