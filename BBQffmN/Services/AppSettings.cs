using System;
using Microsoft.Win32;

namespace Ffm.Services
{
    /// <summary>
    /// 注册表配置持久化（HKCU\ffmSettings）。
    /// 与旧工程使用同一注册表位置，参数命名保持一致，可无缝继承旧配置。
    /// </summary>
    public static class AppSettings
    {
        private const string Root = "ffmSettings";

        public static void Set(string key, object value)
        {
            using (RegistryKey regKey = Registry.CurrentUser.CreateSubKey(Root))
            {
                if (regKey == null) return;

                if (value is bool b)
                    regKey.SetValue(key, b ? "True" : "False");
                else if (value is int i)
                    regKey.SetValue(key, i);
                else if (value is long l)
                    regKey.SetValue(key, l);
                else
                    regKey.SetValue(key, value);
            }
        }

        public static object Get(string key)
        {
            using (RegistryKey regKey = Registry.CurrentUser.OpenSubKey(Root))
            {
                return regKey?.GetValue(key);
            }
        }

        public static bool GetBool(string key, bool fallback = false)
        {
            object v = Get(key);
            if (v == null) return fallback;
            try { return Convert.ToBoolean(v); }
            catch { return fallback; }
        }

        public static int GetInt(string key, int fallback)
        {
            object v = Get(key);
            if (v == null) return fallback;
            int parsed;
            if (int.TryParse(Convert.ToString(v), out parsed)) return parsed;
            return fallback;
        }

        public static string GetString(string key, string fallback = null)
        {
            object v = Get(key);
            return v == null ? fallback : Convert.ToString(v);
        }

        public static void Delete(string key)
        {
            using (RegistryKey regKey = Registry.CurrentUser.OpenSubKey(Root, true))
            {
                if (regKey?.GetValue(key) != null) regKey.DeleteValue(key, false);
            }
        }

        public static void DeleteAll()
        {
            try { Registry.CurrentUser.DeleteSubKeyTree(Root, false); }
            catch { /* 键不存在时忽略 */ }
        }
    }
}
