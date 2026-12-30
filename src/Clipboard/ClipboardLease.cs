using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace SmartPaste
{
    // Access raw global-memory formats only. Never deserialize clipboard objects.
    internal sealed class ClipboardLease
    {
        const uint UnicodeText = 13, FileDrop = 15;
        const int MaxBytes = 64 * 1024 * 1024;
        readonly IntPtr window;
        readonly List<KeyValuePair<uint, byte[]>> original = new List<KeyValuePair<uint, byte[]>>();
        uint version;
        bool replaced;
        uint? restoredVersion;
        public string Text { get; private set; }
        public static uint Version { get { return GetClipboardSequenceNumber(); } }

        [DllImport("user32.dll")] static extern bool OpenClipboard(IntPtr owner);
        [DllImport("user32.dll")] static extern bool CloseClipboard();
        [DllImport("user32.dll")] static extern bool EmptyClipboard();
        [DllImport("user32.dll")] static extern uint EnumClipboardFormats(uint last);
        [DllImport("user32.dll")] static extern IntPtr GetClipboardData(uint format);
        [DllImport("user32.dll")] static extern IntPtr SetClipboardData(uint format, IntPtr data);
        [DllImport("user32.dll")] static extern uint GetClipboardSequenceNumber();
        [DllImport("user32.dll")] static extern IntPtr GetClipboardOwner();
        [DllImport("user32.dll")] static extern bool IsClipboardFormatAvailable(uint format);
        [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern uint RegisterClipboardFormat(string name);
        [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClipboardFormatName(uint format, StringBuilder buffer, int length);
        [DllImport("kernel32.dll")] static extern UIntPtr GlobalSize(IntPtr h);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr h);
        [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr h);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalFree(IntPtr h);

        static readonly uint png = RegisterClipboardFormat("PNG");
        static readonly uint descriptor = RegisterClipboardFormat("FileGroupDescriptorW");
        static readonly uint ansi = RegisterClipboardFormat("FileGroupDescriptor");
        static readonly uint contents = RegisterClipboardFormat("FileContents");
        static readonly uint shell = RegisterClipboardFormat("Shell IDList Array");
        static readonly uint exclude = RegisterClipboardFormat("ExcludeClipboardContentFromMonitorProcessing");
        static readonly uint effect = RegisterClipboardFormat("Preferred DropEffect");

        internal static uint VMwarePaths(IntPtr hwnd,IntPtr publisher,uint? expected,out string[] paths)
        {
            if (!Open(hwnd)) throw new InvalidOperationException("剪贴板忙，请重新粘贴。");
            try
            {
                if (Owner!=publisher || (expected.HasValue && Version!=expected.Value)) throw new OperationCanceledException();
                IntPtr handle=GetClipboardData(FileDrop);
                if (handle==IntPtr.Zero) throw new InvalidOperationException("VMware 尚未提供文件，请稍后重新粘贴。");
                paths=RemoteClipboard.ReadPaths(handle);
                if (Owner!=publisher) throw new OperationCanceledException();
                return Version;
            }
            finally { CloseClipboard(); }
        }

        // A delayed provider may advance the Windows sequence number as its
        // descriptor or path list first renders. Accept that change only while
        // the clipboard is locked by this thread and the owner is unchanged.
        public static uint RenderOffer(IntPtr hwnd,IntPtr publisher,uint expected)
        {
            if (!Open(hwnd)) throw new InvalidOperationException("剪贴板正被占用，请重试。");
            try
            {
                if (Owner!=publisher || Version!=expected) throw new OperationCanceledException();
                uint fmt=HasDescriptor ? (IsClipboardFormatAvailable(descriptor)?descriptor:ansi)
                    : (HasPaths?FileDrop:shell);
                GetClipboardData(fmt);
                if (Owner!=publisher) throw new OperationCanceledException();
                return Version;
            }
            finally { CloseClipboard(); }
        }

        ClipboardLease(IntPtr hwnd) { window = hwnd; }

        public static bool HasDescriptor { get { return IsClipboardFormatAvailable(descriptor) || IsClipboardFormatAvailable(ansi); } }
        public static bool HasContents { get { return IsClipboardFormatAvailable(contents); } }
        public static bool HasPaths { get { return IsClipboardFormatAvailable(FileDrop); } }
        public static bool HasShell { get { return IsClipboardFormatAvailable(shell); } }
        public static IntPtr Owner { get { return GetClipboardOwner(); } }
        public static ClipboardLease ForTransfer(IntPtr hwnd,uint sequence)
        {
            return new ClipboardLease(hwnd) { version=sequence };
        }

        public static bool IsText()
        {
            return IsClipboardFormatAvailable(UnicodeText) && !IsClipboardFormatAvailable(FileDrop)
                && !IsClipboardFormatAvailable(2) && !IsClipboardFormatAvailable(8)
                && !IsClipboardFormatAvailable(17) && !IsClipboardFormatAvailable(14)
                && !IsClipboardFormatAvailable(png) && !HasDescriptor && !HasContents;
        }

        static bool Open(IntPtr owner)
        {
            for (int i=0; i<9; ++i)
            {
                if (OpenClipboard(owner)) return true;
                Thread.Sleep(6);
            }
            return false;
        }

        static byte[] Read(uint format, int limit)
        {
            IntPtr memory = GetClipboardData(format);
            if (memory == IntPtr.Zero) return null;
            ulong size = GlobalSize(memory).ToUInt64();
            if (size == 0 || size > (ulong)limit) return null;
            IntPtr ptr = GlobalLock(memory);
            if (ptr == IntPtr.Zero) return null;
            try
            {
                byte[] bytes = new byte[(int)size];
                Marshal.Copy(ptr,bytes,0,bytes.Length);
                return bytes;
            }
            finally { GlobalUnlock(memory); }
        }

        static bool Put(uint format, byte[] bytes)
        {
            IntPtr memory = GlobalAlloc(0x42, (UIntPtr)bytes.Length);
            if (memory == IntPtr.Zero) return false;
            try
            {
                IntPtr ptr = GlobalLock(memory);
                if (ptr == IntPtr.Zero) return false;
                try { Marshal.Copy(bytes,0,ptr,bytes.Length); }
                finally { GlobalUnlock(memory); }
                if (SetClipboardData(format, memory) == IntPtr.Zero) return false;
                memory = IntPtr.Zero; // ownership transferred to Windows
                return true;
            }
            finally { if (memory != IntPtr.Zero) GlobalFree(memory); }
        }

        public static ClipboardLease Capture(IntPtr hwnd, Rules rules, uint expected)
        {
            if (hwnd == IntPtr.Zero || !Open(hwnd)) throw new InvalidOperationException("剪贴板正被占用，请稍后重新粘贴。");
            try
            {
                if (Version != expected || !IsText()) return null;
                var result = new ClipboardLease(hwnd);
                byte[] data = Read(UnicodeText, MaxBytes);
                if (data == null) throw new InvalidOperationException("无法读取文本，或剪贴板文本超过 64 MB。");
                int n = 0;
                while (n+1 < data.Length && (data[n] != 0 || data[n+1] != 0)) n += 2;
                result.Text = Encoding.Unicode.GetString(data,0,n);
                if (!rules.LongText(result.Text)) return null;
                result.original.Add(new KeyValuePair<uint, byte[]>(UnicodeText, data));
                int available = MaxBytes - data.Length;
                for (uint f=EnumClipboardFormats(0); f != 0; f=EnumClipboardFormats(f))
                {
                    // Windows synthesizes CF_TEXT/CF_OEMTEXT from Unicode. COM
                    // handles are process-specific and must not be replayed.
                    if (f == UnicodeText || f == 1 || f == 7) continue;
                    if (f < 0xC000 && f != 16) return null;
                    var name = new StringBuilder(256);
                    GetClipboardFormatName(f, name, name.Capacity);
                    string key = name.ToString();
                    if (key == "DataObject" || key == "Ole Private Data" || key == "OleClipboardPersistOnFlush"
                        || key == "Embed Source" || key == "Object Descriptor") continue;
                    byte[] extra = Read(f, available);
                    if (extra == null)
                    {
                        // Some producers advertise empty marker formats.
                        if (key == "HTML Format" || key == "Rich Text Format" || f == exclude) return null;
                        continue;
                    }
                    available -= extra.Length;
                    result.original.Add(new KeyValuePair<uint, byte[]>(f,extra));
                }
                result.version = Version;
                return result;
            }
            finally { CloseClipboard(); }
        }

        public bool Publish(params string[] absolutePaths)
        {
            // DROPFILES + absolute UTF-16 file list with two terminating NULs.
            if (absolutePaths==null || absolutePaths.Length==0) return false;
            byte[] path = Encoding.Unicode.GetBytes(String.Join("\0",absolutePaths) + "\0\0");
            byte[] drop = new byte[20 + path.Length];
            drop[0] = 20;
            drop[16] = 1;
            Buffer.BlockCopy(path,0,drop,20,path.Length);
            if (replaced || !Open(window)) return false;
            try
            {
                if (Version != version || !EmptyClipboard()) return false;
                try
                {
                    if (!Put(FileDrop, drop)) return false;
                    Put(effect, BitConverter.GetBytes(1));
                    Put(exclude, BitConverter.GetBytes(1));
                    replaced = true;
                    return true;
                }
                finally
                {
                    if (!replaced) WriteOriginal();
                    version = Version;
                }
            }
            finally { CloseClipboard(); }
        }

        bool WriteOriginal()
        {
            bool success = true;
            foreach (var entry in original) success &= Put(entry.Key,entry.Value);
            return success;
        }

        public bool Current
        {
            get { return replaced && Version == version && GetClipboardOwner() == window; }
        }

        // A rapid second shortcut can outlive the restore timer. Only the exact
        // file-to-text transition made by this lease is safe to replay.
        public bool WasRestored(uint before, uint after)
        {
            return before == version && restoredVersion == after;
        }

        // A newer copy always wins. Compare while holding the clipboard lock.
        public bool Restore()
        {
            if (!replaced) return true;
            if (!Open(window)) return false;
            bool wrote = false;
            try
            {
                if (!Current) { replaced = false; return true; }
                if (!EmptyClipboard()) return false;
                replaced = false;
                wrote = WriteOriginal();
                return wrote;
            }
            finally
            {
                CloseClipboard();
                // Windows can synthesize ANSI/OEM formats on close and
                // advance the sequence number before the next shortcut.
                if (wrote)
                {
                    uint after = Version;
                    if (GetClipboardOwner() == window) restoredVersion = after;
                }
            }
        }
    }
}
