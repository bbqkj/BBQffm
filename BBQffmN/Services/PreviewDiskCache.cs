using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace Ffm.Services
{
    /// <summary>
    /// 预览帧的磁盘缓存（R61）：**一个视频一个文件**，追加写、按索引随机读。
    /// <para>
    /// 为什么不用「一帧一个 jpg 文件」：一次拖动要连着读几十帧，每帧都 open/close 一个文件、
    /// 还要在目录里枚举上千个名字 —— 这才是磁盘缓存慢的地方（真在解 4K 时看不出来，缓存化以后就成了瓶颈）。
    /// 打包成单文件后：读一帧 = 一次 Seek + 一次 Read，索引在打开时扫一遍（只读记录头，跳过数据）。
    /// </para>
    /// <para>
    /// 格式（全部小端）：重复的 <c>[bucket:int64][len:int32][jpeg bytes]</c>。
    /// 追加写 ⇒ 不需要重写索引、写一半断电也只是尾部多一条残记录（打开时按 len 合法性丢弃并截断）。
    /// </para>
    /// </summary>
    public sealed class PreviewDiskCache
    {
        /// <summary>单条记录允许的最大长度（防止把损坏的长度当偏移读飞）。</summary>
        private const int MaxRecordBytes = 4 * 1024 * 1024;

        private readonly object _lock = new object();
        private readonly Dictionary<long, Entry> _index = new Dictionary<long, Entry>();
        private long _validEnd;
        private long _bytes;

        private struct Entry
        {
            public long Offset;
            public int Length;
        }

        /// <summary>缓存文件绝对路径（可能尚未创建）。</summary>
        public string FilePath { get; private set; }

        /// <summary>已缓存多少帧。</summary>
        public int Count { get { lock (_lock) return _index.Count; } }

        /// <summary>缓存文件体积（字节）。</summary>
        public long Bytes { get { lock (_lock) return _bytes; } }

        public PreviewDiskCache(string filePath)
        {
            FilePath = filePath;
            Load();
        }

        /// <summary>视频 → 缓存文件路径（可读前缀 + 8 位指纹，同名 / 换文件不会串味）。</summary>
        public static string KeyFor(string videoPath)
        {
            string name = "video";
            long len = 0, ticks = 0;
            try
            {
                var fi = new FileInfo(videoPath);
                name = Path.GetFileNameWithoutExtension(fi.Name);
                len = fi.Length;
                ticks = fi.LastWriteTimeUtc.Ticks;
            }
            catch { }

            var sb = new StringBuilder();
            foreach (char c in name)
            {
                if (sb.Length >= 24) break;
                if (char.IsLetterOrDigit(c) || c > 0x7F) sb.Append(c);
                else if (sb.Length > 0 && sb[sb.Length - 1] != '_') sb.Append('_');
            }
            if (sb.Length == 0) sb.Append("video");

            uint h = 2166136261;                                  // FNV-1a 32
            string seed = (videoPath ?? "").ToLowerInvariant() + "|" + len + "|" + ticks;
            for (int i = 0; i < seed.Length; i++) { h ^= seed[i]; h *= 16777619; }
            return sb.ToString() + "_" + h.ToString("x8", CultureInfo.InvariantCulture);
        }

        private void Load()
        {
            lock (_lock)
            {
                _index.Clear();
                _bytes = 0;
                _validEnd = 0;
                try
                {
                    if (!File.Exists(FilePath)) return;
                    using (var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                    {
                        long len = fs.Length;
                        byte[] head = new byte[12];
                        long pos = 0;
                        while (pos + 12 <= len)
                        {
                            fs.Position = pos;
                            if (fs.Read(head, 0, 12) != 12) break;

                            long bucket = BitConverter.ToInt64(head, 0);
                            int size = BitConverter.ToInt32(head, 8);
                            if (size <= 0 || size > MaxRecordBytes || pos + 12 + size > len) break;   // 残记录

                            _index[bucket] = new Entry { Offset = pos + 12, Length = size };
                            pos += 12 + size;
                        }
                        _validEnd = pos;
                        _bytes = pos;
                    }
                }
                catch { _index.Clear(); _validEnd = 0; _bytes = 0; }
            }
        }

        /// <summary>这一桶已经有缓存了吗。</summary>
        public bool Contains(long bucket)
        {
            lock (_lock) return _index.ContainsKey(bucket);
        }

        /// <summary>
        /// 把已有的桶号拷进 <paramref name="into"/>（给界面画「已缓存区段」用）。
        /// 只读一次索引，不碰文件；调用频率按秒级算，可以不做的更省。
        /// </summary>
        public void CopyBuckets(List<long> into)
        {
            if (into == null) return;
            lock (_lock)
            {
                foreach (long b in _index.Keys) into.Add(b);
            }
        }

        /// <summary>读一帧。没有 / 读失败返回 false。</summary>
        public bool TryGet(long bucket, out byte[] data)
        {
            data = null;
            Entry e;
            lock (_lock)
            {
                if (!_index.TryGetValue(bucket, out e)) return false;
                try
                {
                    using (var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                    {
                        fs.Position = e.Offset;
                        var buf = new byte[e.Length];
                        int read = 0;
                        while (read < e.Length)
                        {
                            int n = fs.Read(buf, read, e.Length - read);
                            if (n <= 0) break;
                            read += n;
                        }
                        if (read != e.Length) return false;
                        data = buf;
                        return true;
                    }
                }
                catch { return false; }
            }
        }

        /// <summary>追加一帧（已存在则跳过）。返回是否真的写入。</summary>
        public bool Append(long bucket, byte[] data)
        {
            if (data == null || data.Length == 0 || data.Length > MaxRecordBytes) return false;
            lock (_lock)
            {
                if (_index.ContainsKey(bucket)) return false;
                try
                {
                    string dir = Path.GetDirectoryName(FilePath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                    // 上次可能是断电留下的残记录 → 先截到最后一个完整记录的位置
                    if (File.Exists(FilePath) && new FileInfo(FilePath).Length != _validEnd)
                    {
                        using (var trim = new FileStream(FilePath, FileMode.Open, FileAccess.Write, FileShare.Read))
                            trim.SetLength(_validEnd);
                    }

                    byte[] head = new byte[12];
                    Buffer.BlockCopy(BitConverter.GetBytes(bucket), 0, head, 0, 8);
                    Buffer.BlockCopy(BitConverter.GetBytes(data.Length), 0, head, 8, 4);

                    using (var fs = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.Read))
                    {
                        fs.Write(head, 0, 12);
                        fs.Write(data, 0, data.Length);
                        fs.Flush();
                        _validEnd += 12 + data.Length;
                    }
                    _index[bucket] = new Entry { Offset = _validEnd - data.Length, Length = data.Length };
                    _bytes = _validEnd;
                    return true;
                }
                catch { return false; }
            }
        }

        /// <summary>删掉整个缓存文件（换画质 / 换密度 / 手动清空时用）。</summary>
        public void Delete()
        {
            lock (_lock)
            {
                _index.Clear();
                _bytes = 0;
                _validEnd = 0;
                try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { }
            }
        }
    }
}
