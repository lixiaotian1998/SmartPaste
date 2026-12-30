using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Threading;
using System.Diagnostics;
using System.Linq;

namespace SmartPaste
{
    internal static class RemoteClipboard
    {
        [DllImport("ole32.dll", PreserveSig=false)]
        static extern void OleGetClipboard([MarshalAs(UnmanagedType.Interface)] out IDataObject data);
        [DllImport("ole32.dll")] static extern void ReleaseStgMedium(ref STGMEDIUM medium);
        [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern uint RegisterClipboardFormat(string name);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalAlloc(uint flags,UIntPtr size);
        [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr handle);
        [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr handle);
        [DllImport("shell32.dll",CharSet=CharSet.Unicode)] static extern uint DragQueryFile(IntPtr h,uint index,StringBuilder name,uint size);
        [DllImport("shell32.dll",PreserveSig=false)]
        static extern void SHCreateShellItemArrayFromDataObject(IDataObject data,ref Guid iid,out IShellItemArray array);
        [ComImport,Guid("b63ea76d-1f85-456f-a19c-48159efa858b"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItemArray
        {
            void BindToHandler(); void GetPropertyStore(); void GetPropertyDescriptionList(); void GetAttributes();
            void GetCount(out uint count);
            void GetItemAt(uint index,out IShellItem item);
        }
        [ComImport,Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        interface IShellItem
        {
            void BindToHandler(); void GetParent();
            void GetDisplayName(uint kind,[MarshalAs(UnmanagedType.LPWStr)] out string name);
        }

        internal static bool IsVMware(string image)
        {
            switch ((image??"").ToLowerInvariant())
            {
                case "vmware.exe": case "vmware-vmx.exe": case "vmware-vmx-debug.exe":
                case "vmware-kvm.exe": case "vmplayer.exe": case "vmtoolsd.exe":
                case "vmware-user.exe": return true;
                default: return false;
            }
        }

        internal static string Provider(IntPtr hwnd)
        {
            uint pid;
            Input.GetWindowThreadProcessId(hwnd,out pid);
            return Path.GetFileName(Input.Image(pid));
        }

        public static bool IsRemoteSource(string image)
        {
            if(IsVMware(image)) return true;
            switch ((image??"").ToLowerInvariant())
            {
                case "rdpclip.exe": case "mstsc.exe": case "msrdc.exe":
                case "rdclient.windows.exe": return true;
                default: return false;
            }
        }

        public static bool Offered()
        {
            if (ClipboardLease.HasDescriptor && !ClipboardLease.HasPaths) return true;
            if (!ClipboardLease.HasPaths && !ClipboardLease.HasShell) return false;
            return IsRemoteSource(Provider(ClipboardLease.Owner));
        }

        static string[] FromDrop(IDataObject data)
        {
            var f=new FORMATETC { cfFormat=15,dwAspect=DVASPECT.DVASPECT_CONTENT,lindex=-1,tymed=TYMED.TYMED_HGLOBAL };
            STGMEDIUM result;
            data.GetData(ref f,out result);
            try
            {
                if (result.tymed!=TYMED.TYMED_HGLOBAL || result.unionmember==IntPtr.Zero) throw new InvalidDataException();
                return ReadPaths(result.unionmember);
            }
            finally { ReleaseStgMedium(ref result); }
        }

        internal static string[] ReadPaths(IntPtr drop)
        {
            uint n=DragQueryFile(drop,0xffffffff,null,0);
            ValidateCount(n);
            string[] paths=new string[n];
            for(uint i=0;i<n;i++)
            {
                var buffer=new StringBuilder(32768);
                uint len=DragQueryFile(drop,i,buffer,(uint)buffer.Capacity);
                if (len==0 || len>=buffer.Capacity-1) throw new InvalidDataException();
                paths[i]=buffer.ToString();
            }
            return paths;
        }

        // Workstation may advertise the *previous* VMwareDnD directory until
        // the drop target identifies itself. Even an existing path can be stale.
        // Match a Shell file-system folder receiving a copy into our staging dir.
        static void RequestVMwareFiles(IDataObject data)
        {
            uint id=RegisterClipboardFormat("TargetCLSID");
            if (id==0) throw new InvalidOperationException("无法注册文件夹剪贴板格式。");
            var format=new FORMATETC { cfFormat=unchecked((short)id), dwAspect=DVASPECT.DVASPECT_CONTENT,
                lindex=-1, tymed=TYMED.TYMED_HGLOBAL };
            byte[] folder=new Guid("f3364ba0-65b9-11ce-a9ba-00aa004ae837").ToByteArray();
            var medium=new STGMEDIUM { tymed=TYMED.TYMED_HGLOBAL,
                unionmember=GlobalAlloc(0x42,(UIntPtr)folder.Length) };
            if (medium.unionmember==IntPtr.Zero) throw new OutOfMemoryException();
            try
            {
                IntPtr buffer=GlobalLock(medium.unionmember);
                if (buffer==IntPtr.Zero) throw new OutOfMemoryException();
                try { Marshal.Copy(folder,0,buffer,folder.Length); }
                finally { GlobalUnlock(medium.unionmember); }

                // Workstation 17.6 returns E_NOTIMPL but starts GetFiles on
                // the subsequent CF_HDROP request on this same data object.
                try { data.SetData(ref format,ref medium,false); }
                catch (NotImplementedException) {}
                catch (COMException e)
                {
                    // A flushed, already materialized drop rejects SetData
                    // with E_FAIL. It is still readable through GetData.
                    if (e.ErrorCode!=unchecked((int)0x80004001) && e.ErrorCode!=unchecked((int)0x80040064)
                        && e.ErrorCode!=unchecked((int)0x80004005)) throw;
                }
            }
            finally { ReleaseStgMedium(ref medium); }
        }

        // Do not force WM_RENDERFORMAT before the OLE request.
        internal static uint ExtractVMware(IntPtr window,IntPtr source,uint sequence,
            Transfer batch,Action<long,long> report,Func<bool> stopped)
        {
            if(stopped() || source!=ClipboardLease.Owner || sequence!=ClipboardLease.Version)
                throw new OperationCanceledException();
            if (!ClipboardLease.HasPaths)
            {
                Extract(batch,report,delegate { return stopped() || source!=ClipboardLease.Owner ||
                    sequence!=ClipboardLease.Version; });
                return sequence;
            }
            string[] paths;
            IDataObject data;
            OleGetClipboard(out data);
            if (data==null) throw new InvalidOperationException("VMware 剪贴板已失效，请重新复制文件。");
            try
            {
                if (stopped() || source!=ClipboardLease.Owner || sequence!=ClipboardLease.Version)
                    throw new OperationCanceledException();
                RequestVMwareFiles(data);
                if (stopped() || source!=ClipboardLease.Owner || sequence!=ClipboardLease.Version)
                    throw new OperationCanceledException();
                // The first GetData starts GetFiles and blocks, but returns a
                // snapshot from BEFORE the transfer. Never open that path,
                // even if a same-named file exists. Re-read the same OLE
                // object without a second SetData (which would transfer twice).
                string[] preview=FromDrop(data);
                if (stopped() || source!=ClipboardLease.Owner || sequence!=ClipboardLease.Version)
                    throw new OperationCanceledException();
                paths=FromDrop(data);
                if (!preview.Select(Path.GetFileName).SequenceEqual(paths.Select(Path.GetFileName),StringComparer.OrdinalIgnoreCase))
                    throw new OperationCanceledException();
            }
            finally { if (Marshal.IsComObject(data)) Marshal.ReleaseComObject(data); }
            if (stopped() || source!=ClipboardLease.Owner) throw new OperationCanceledException();
            // Some delayed renderers advance the sequence during the fetch.
            // Revalidate all paths under the clipboard lock in that case.
            uint rendered=ClipboardLease.Version;
            if (sequence!=rendered)
            {
                string[] actual;
                uint after=ClipboardLease.VMwarePaths(window,source,rendered,out actual);
                if (!paths.SequenceEqual(actual,StringComparer.OrdinalIgnoreCase))
                    throw new OperationCanceledException();
                sequence=after;
                paths=actual;
            }
            CopyPaths(paths,batch,report,delegate { return stopped() || source!=ClipboardLease.Owner ||
                sequence!=ClipboardLease.Version; });
            return sequence;
        }

        static string[] FromShell(IDataObject data)
        {
            Guid iid=typeof(IShellItemArray).GUID;
            IShellItemArray array;
            SHCreateShellItemArrayFromDataObject(data,ref iid,out array);
            try
            {
                uint count;
                array.GetCount(out count);
                ValidateCount(count);
                string[] result=new string[count];
                for(uint i=0;i<count;i++)
                {
                    IShellItem item;
                    array.GetItemAt(i,out item);
                    try { item.GetDisplayName(0x80058000,out result[i]); }
                    finally { Marshal.ReleaseComObject(item); }
                }
                return result;
            }
            finally { Marshal.ReleaseComObject(array); }
        }

        static void ValidateCount(uint n)
        {
            if(n==0 || n>100) throw new InvalidOperationException("请一次复制 1 到 100 个普通文件。");
        }

        // A path can exist before VMware closes the writer. Obtain the length
        // from the same read handle used for copying, never from a partial file.
        static FileStream OpenReady(string path, Stopwatch elapsed,Func<bool> cancelled)
        {
            while(true)
            {
                if(cancelled()) throw new OperationCanceledException();
                try
                {
                    FileAttributes attrs=File.GetAttributes(path);
                    if ((attrs&(FileAttributes.ReparsePoint|FileAttributes.Directory))!=0)
                        throw new InvalidOperationException("请复制普通文件，文件夹可先压缩后再粘贴。");
                    return new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,131072,FileOptions.SequentialScan);
                }
                catch(IOException error)
                {
                    int code=error.HResult&65535;
                    if(code!=2 && code!=3 && code!=32 && code!=33) throw;
                    if(elapsed.Elapsed.TotalSeconds>=60)
                        throw new InvalidOperationException("VMware 文件还未就绪。请检查虚拟机连接，再按 Ctrl+V。");
                }
                Thread.Sleep(80);
            }
        }

        internal static void CopyPaths(string[] paths,Transfer batch,Action<long,long> report,Func<bool> cancelled)
        {
            ValidateCount((uint)paths.Length);
            long total=0, copied=0;
            var inputs=new FileStream[paths.Length];
            var wait=Stopwatch.StartNew();
            try
            {
            for(int i=0;i<paths.Length;i++)
            {
                if (cancelled()) throw new OperationCanceledException();
                string path=paths[i];
                if(String.IsNullOrEmpty(path) || path.Length<4 || path[1]!=':' || path[2]!='\\' ||
                    !Char.IsLetter(path[0]) || path.IndexOf(':',2)>=0 || !Attachments.SafeName(Path.GetFileName(path)) ||
                    new DriveInfo(path.Substring(0,1)).DriveType!=DriveType.Fixed)
                    throw new InvalidOperationException("远程软件未提供可读取的本地文件。请尝试先粘贴到资源管理器。");
                inputs[i]=OpenReady(path,wait,cancelled);
                if(inputs[i].Length>2147483648L-total) throw new InvalidOperationException("一次中转的文件合计不能超过 2 GiB。");
                total+=inputs[i].Length;
            }
            byte[] buffer=new byte[131072];
            var used=new System.Collections.Generic.HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for(int i=0;i<paths.Length;i++)
            {
                string name=Path.GetFileName(paths[i]);
                for(int k=2;!used.Add(name);k++)
                    name=Path.GetFileNameWithoutExtension(paths[i])+" ("+k+")"+Path.GetExtension(paths[i]);
                var input=inputs[i];
                using(var output=batch.Open(name))
                {
                    int n;
                    while((n=input.Read(buffer,0,buffer.Length))!=0)
                    {
                        if(cancelled()) throw new OperationCanceledException();
                        output.Write(buffer,0,n);
                        copied+=n;
                        report(copied,total);
                    }
                    if(output.Length!=input.Length) throw new EndOfStreamException();
                }
            }
            }
            finally { foreach(var stream in inputs) if(stream!=null) stream.Dispose(); }
        }

        internal static void Extract(Transfer batch,Action<long,long> report,Func<bool> cancelled)
        {
            IDataObject data;
            OleGetClipboard(out data);
            if (data==null) throw new InvalidOperationException("远程剪贴板已失效，请重新复制文件。");
            try
            {
                if(cancelled()) throw new OperationCanceledException();
                if (ClipboardLease.HasDescriptor && (ClipboardLease.HasContents || !ClipboardLease.HasPaths))
                {
                    VirtualFiles.Extract(data,batch.Open,report,cancelled);
                    return;
                }
                CopyPaths(ClipboardLease.HasPaths ? FromDrop(data) : FromShell(data),batch,report,cancelled);
            }
            finally { if(Marshal.IsComObject(data)) Marshal.ReleaseComObject(data); }
        }
    }
}
