using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace SmartPaste
{
    internal static class VirtualFiles
    {
        const long Limit = 2L * 1024 * 1024 * 1024;
        const int FileSizeFlag = 64, AttributesFlag = 4, NameOffset = 72;
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern uint RegisterClipboardFormat(string name);
        [DllImport("kernel32.dll")]
        static extern UIntPtr GlobalSize(IntPtr handle);
        [DllImport("kernel32.dll")]
        static extern IntPtr GlobalLock(IntPtr handle);
        [DllImport("kernel32.dll")]
        static extern bool GlobalUnlock(IntPtr handle);
        [DllImport("ole32.dll")]
        static extern void ReleaseStgMedium(ref STGMEDIUM medium);

        sealed class Entry
        {
            internal string Name;
            internal long Size;
        }

        static void CheckCancel(Func<bool> cancelled)
        {
            if (cancelled != null && cancelled()) throw new OperationCanceledException();
        }

        static STGMEDIUM Get(IDataObject data, int index, Func<bool> cancelled, out bool fallback)
        {
            bool group = index == -1;
            for (int attempt = 0; ; attempt++)
            {
                CheckCancel(cancelled);
                fallback = attempt != 0;
                string name = group ? (fallback ? "FileGroupDescriptor" : "FileGroupDescriptorW") : "FileContents";
                uint id = RegisterClipboardFormat(name);
                if (id == 0) throw new InvalidOperationException("注册虚拟文件格式失败。");
                var format = new FORMATETC { cfFormat = unchecked((short)id), lindex = index,
                    dwAspect = DVASPECT.DVASPECT_CONTENT, tymed = group || fallback ? TYMED.TYMED_HGLOBAL : TYMED.TYMED_ISTREAM };
                try
                {
                    STGMEDIUM medium;
                    data.GetData(ref format, out medium);
                    return medium;
                }
                catch (COMException error)
                {
                    uint code = unchecked((uint)error.ErrorCode);
                    if (fallback || (code != 0x80040064 && code != 0x80040069 && code != 0x8004006A)) throw;
                }
            }
        }

        static void Release(ref STGMEDIUM medium)
        {
            if (medium.tymed == TYMED.TYMED_FILE && medium.pUnkForRelease == null)
                Marshal.FreeCoTaskMem(medium.unionmember);
            else ReleaseStgMedium(ref medium);
        }

        static string UniqueName(string name, HashSet<string> used)
        {
            if (String.IsNullOrWhiteSpace(name) || name.Length > 255 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || name.EndsWith(".", StringComparison.Ordinal) || name.EndsWith(" ", StringComparison.Ordinal))
                throw new InvalidOperationException("虚拟文件名或路径不安全。");
            foreach (char character in name)
                if (Char.IsControl(character) || (character >= '\u202a' && character <= '\u202e')
                    || (character >= '\u2066' && character <= '\u2069'))
                    throw new InvalidOperationException("文件名包含控制字符。");
            string device = name.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
            if (device == "CON" || device == "NUL" || device == "PRN" || device == "AUX" || device == "CONIN$"
                || device == "CONOUT$" || device == "CLOCK$" || (device.Length == 4 && (device.StartsWith("COM", StringComparison.Ordinal)
                || device.StartsWith("LPT", StringComparison.Ordinal)) && "0123456789¹²³".IndexOf(device[3]) >= 0))
                throw new InvalidOperationException("文件名包含保留设备名。");
            int dot = name.LastIndexOf('.');
            if (dot <= 0) dot = name.Length;
            string candidate = name;
            for (int number = 2; !used.Add(candidate); number++)
            {
                candidate = name.Insert(dot, " (" + number + ")");
                if (candidate.Length > 255) throw new InvalidOperationException("重名文件添加序号后过长。");
            }
            return candidate;
        }

        static Entry[] Describe(IDataObject data, Func<bool> cancelled, out long total)
        {
            bool ansi;
            STGMEDIUM medium = Get(data, -1, cancelled, out ansi);
            IntPtr memory = IntPtr.Zero;
            try
            {
                if (medium.tymed != TYMED.TYMED_HGLOBAL || medium.unionmember == IntPtr.Zero)
                    throw new InvalidOperationException("文件描述介质无效。");
                ulong capacity = GlobalSize(medium.unionmember).ToUInt64();
                if (capacity < 4 || (memory = GlobalLock(medium.unionmember)) == IntPtr.Zero)
                    throw new InvalidOperationException("文件描述数据不可用。");
                int count = Marshal.ReadInt32(memory);
                int stride = NameOffset + (ansi ? 260 : 520);
                if (count < 1 || count > 100 || capacity < (ulong)(4 + count * stride))
                    throw new InvalidOperationException("文件列表不完整或数量超出 1 至 100 个的范围。");
                Encoding encoding = ansi ? Encoding.GetEncoding(Encoding.Default.CodePage, EncoderFallback.ExceptionFallback,
                    DecoderFallback.ExceptionFallback) : new UnicodeEncoding(false, false, true);
                var entries = new Entry[count];
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var bytes = new byte[stride - NameOffset];
                total = 0;
                bool unknown = false;
                for (int index = 0; index < count; index++)
                {
                    IntPtr descriptor = IntPtr.Add(memory, 4 + index * stride);
                    int flags = Marshal.ReadInt32(descriptor);
                    if ((flags & AttributesFlag) != 0 && (Marshal.ReadInt32(descriptor, 36) & 0x10) != 0)
                        throw new InvalidOperationException("不支持传输目录。");
                    long size = -1;
                    if ((flags & FileSizeFlag) != 0)
                    {
                        size = unchecked((uint)Marshal.ReadInt32(descriptor, 68));
                        if (Marshal.ReadInt32(descriptor, 64) != 0 || size > Limit - total)
                            throw new InvalidOperationException("文件总大小超过 2 GiB。");
                        total += size;
                    }
                    else unknown = true;
                    Marshal.Copy(IntPtr.Add(descriptor, NameOffset), bytes, 0, bytes.Length);
                    int length = 0;
                    while (length < bytes.Length && (bytes[length] != 0 || (!ansi && bytes[length + 1] != 0)))
                        length += ansi ? 1 : 2;
                    if (length == bytes.Length) throw new InvalidOperationException("文件名缺少结束符。");
                    entries[index] = new Entry { Name = UniqueName(encoding.GetString(bytes, 0, length), names), Size = size };
                }
                if (unknown) total = -1;
                return entries;
            }
            finally
            {
                if (memory != IntPtr.Zero) GlobalUnlock(medium.unionmember);
                Release(ref medium);
            }
        }

        internal static void Extract(IDataObject data, Func<string, Stream> openDestination,
            Action<long, long> progress, Func<bool> cancelled)
        {
            try
            {
                if (data == null || openDestination == null) throw new InvalidOperationException("缺少数据源或目标流。");
                long total, done = 0;
                Entry[] entries = Describe(data, cancelled, out total);
                CheckCancel(cancelled);
                if (progress != null) progress(0, total);
                var buffer = new byte[65536];
                for (int index = 0; index < entries.Length; index++)
                {
                    bool fallback;
                    STGMEDIUM medium = Get(data, index, cancelled, out fallback);
                    try
                    {
                        CheckCancel(cancelled);
                        Entry entry = entries[index];
                        if (medium.unionmember == IntPtr.Zero || (medium.tymed != TYMED.TYMED_ISTREAM && medium.tymed != TYMED.TYMED_HGLOBAL))
                            throw new InvalidOperationException("文件内容介质无效。");
                        using (Stream output = openDestination(entry.Name))
                        {
                            if (output == null || !output.CanWrite) throw new InvalidOperationException("目标流不可写。");
                            long start = done;
                            Action<int> write = count => {
                                CheckCancel(cancelled);
                                if (count > Limit - done) throw new InvalidOperationException("文件总大小超过 2 GiB。");
                                if (entry.Size >= 0 && done - start + count > entry.Size)
                                    throw new InvalidOperationException("文件内容超过声明长度。");
                                output.Write(buffer, 0, count);
                                done += count;
                                if (progress != null) progress(done, total);
                                CheckCancel(cancelled);
                            };
                            CheckCancel(cancelled);
                            if (medium.tymed == TYMED.TYMED_ISTREAM) ReadStream(medium.unionmember, buffer, write);
                            else ReadMemory(medium.unionmember, entry.Size, Limit - done, buffer, write);
                            CheckCancel(cancelled);
                            if (entry.Size >= 0 && done - start != entry.Size)
                                throw new InvalidOperationException("文件内容提前结束。");
                        }
                    }
                    finally { Release(ref medium); }
                }
                CheckCancel(cancelled);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception error)
            {
                if (error.HResult == unchecked((int)0x800704C7) || error.HResult == unchecked((int)0x80010002)
                    || error.HResult == unchecked((int)0x80004004))
                    throw new OperationCanceledException("虚拟文件传输已取消。", error);
                if (cancelled != null)
                {
                    bool stopped;
                    try { stopped = cancelled(); } catch { stopped = false; }
                    if (stopped) throw new OperationCanceledException();
                }
                throw new InvalidOperationException("虚拟文件传输失败。" + error.Message, error);
            }
        }

        static void ReadStream(IntPtr pointer, byte[] buffer, Action<int> write)
        {
            IntPtr read = Marshal.AllocCoTaskMem(sizeof(int));
            object source = null;
            try
            {
                source = Marshal.GetObjectForIUnknown(pointer);
                var stream = (IStream)source;
                try { stream.Seek(0, 0, IntPtr.Zero); }
                catch (NotSupportedException) { }
                catch (NotImplementedException) { }
                catch (COMException error)
                {
                    if (error.ErrorCode != unchecked((int)0x80030001) && error.ErrorCode != unchecked((int)0x80004001)) throw;
                }
                while (true)
                {
                    Marshal.WriteInt32(read, -1);
                    stream.Read(buffer, buffer.Length, read);
                    int count = Marshal.ReadInt32(read);
                    if (count == 0) return;
                    if (count < 0 || count > buffer.Length) throw new InvalidOperationException("源流返回了无效长度。");
                    write(count);
                }
            }
            finally
            {
                Marshal.FreeCoTaskMem(read);
                if (source != null && Marshal.IsComObject(source)) Marshal.ReleaseComObject(source);
            }
        }

        static void ReadMemory(IntPtr handle, long size, long remaining, byte[] buffer, Action<int> write)
        {
            ulong capacity = GlobalSize(handle).ToUInt64();
            if (capacity == 0 && size < 0) throw new InvalidOperationException("文件内存长度未知且内容不可用。");
            if (size < 0 && capacity > (ulong)remaining) throw new InvalidOperationException("文件总大小超过 2 GiB。");
            if (size < 0) size = (long)capacity;
            if ((ulong)size > capacity || size > remaining) throw new InvalidOperationException("文件内存长度不足或超限。");
            if (size == 0) return;
            IntPtr memory = GlobalLock(handle);
            if (memory == IntPtr.Zero) throw new InvalidOperationException("文件内容不可用。");
            try
            {
                for (long offset = 0; offset < size; )
                {
                    int count = (int)Math.Min(buffer.Length, size - offset);
                    Marshal.Copy(IntPtr.Add(memory, (int)offset), buffer, 0, count);
                    write(count);
                    offset += count;
                }
            }
            finally { GlobalUnlock(handle); }
        }
    }
}
