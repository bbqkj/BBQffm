using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;

namespace Ffm.Services
{
    /// <summary>
    /// TextBox 上的**文件**拖放（R59 首次引入，R82 扩到「目标文件」框，R83 收成唯一一套实现，
    /// R87 压缩页改由**页面根节点**统一拦）。
    /// <para>
    /// 为什么必须在 Preview（隧道）阶段拦一手：WPF 的 <see cref="TextBoxBase"/> 把
    /// <c>AllowDrop</c> 的默认值改成了 true（为了支持拖文本进来），于是**文件**拖到输入框上时
    /// 事件先被 TextBox 自己接走 —— 它只认文本，判成不可放置（光标变「禁止」并
    /// <c>Handled=true</c>），永远冒泡不到页面级的 <c>Drop</c>。
    /// </para>
    /// <para>
    /// 现在的分工：压缩页整页只有根节点一对 <c>PreviewDragOver / PreviewDrop</c>（框上不再挂任何
    /// 拖放事件，两个框行为完全一致）；批量页的「目标文件」框仍挂 <c>OnInputBoxDragOver /
    /// OnInputBoxDrop</c>（那页没有输入框，目标框是统一的输出位置）。
    /// </para>
    /// </summary>
    internal static class FileDropHelper
    {
        /// <summary>拖的东西是文件吗（拖文本返回 false，仍交给 TextBox 自己处理）。</summary>
        public static bool HasFiles(DragEventArgs e)
        {
            return e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop);
        }

        /// <summary>隧道阶段（PreviewDragOver）调用：文件 → 允许复制；文本 → 放行。</summary>
        public static void PreviewDragOver(DragEventArgs e)
        {
            if (!HasFiles(e)) return;
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }

        /// <summary>取拖入的文件列表；不是文件拖放（或空列表）返回 null。</summary>
        public static string[] Files(DragEventArgs e)
        {
            if (!HasFiles(e)) return null;
            var files = e.Data.GetData(DataFormats.FileDrop) as string[];
            return files != null && files.Length > 0 ? files : null;
        }

        /// <summary>
        /// 「目标文件」框：拖进来的东西代表「要写成什么名字」，直接填完整路径。
        /// <para>
        /// 拖进来的是**目录**时，意思是「输出放到这个目录里」，文件名沿用当前目标名
        /// （空则用 <paramref name="fallbackName"/>）—— 直接把目录填进框里会让 ffmpeg
        /// 把目录当文件名，必然失败。
        /// </para>
        /// </summary>
        public static void DropToOutput(TextBox box, DragEventArgs e, string fallbackName)
        {
            string[] files = Files(e);
            if (files == null) return;
            e.Handled = true;

            string p = files[0];
            if (Directory.Exists(p))
            {
                string name = Path.GetFileName(box.Text);
                if (string.IsNullOrEmpty(name)) name = fallbackName;
                if (string.IsNullOrEmpty(name)) name = "output.mp4";
                p = Path.Combine(p, name);
            }
            box.Text = p;
        }

        /// <summary>
        /// 配置页「输出文件夹」框（R106）：拖进来一个文件夹就把它填进框里。
        /// <para>
        /// 拖的是**文件**时取它所在目录 —— 用户脑子里想的是「放到这个视频旁边」，
        /// 直接忽略这次拖放会让人以为拖放坏了。
        /// </para>
        /// </summary>
        public static void DropFolderToBox(TextBox box, DragEventArgs e)
        {
            string[] files = Files(e);
            if (files == null) return;
            e.Handled = true;

            string dir = DirFromDrop(files);
            if (!string.IsNullOrEmpty(dir)) box.Text = dir;
        }

        /// <summary>
        /// 从拖放的文件列表算出「输出文件夹」框该填的目录：文件夹用它自己，
        /// 拖的是文件时取它所在目录。纯函数（不碰 UI），自检可以直接调。
        /// </summary>
        public static string DirFromDrop(string[] files)
        {
            if (files == null || files.Length == 0) return null;

            foreach (string f in files)
            {
                if (string.IsNullOrEmpty(f)) continue;
                if (Directory.Exists(f))
                    return f.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }

            string dir = Path.GetDirectoryName(files[0]);
            return string.IsNullOrEmpty(dir) ? null : dir;
        }
    }
}
