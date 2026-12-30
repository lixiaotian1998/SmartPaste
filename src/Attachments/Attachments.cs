using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;

namespace SmartPaste
{
    // Only files created by this process and recorded by volume + file ID may be
    // removed. The handle used for the ownership check is also used for deletion.
    internal static class OwnedFile
    {
        [StructLayout(LayoutKind.Sequential)]
        struct Info
        {
            public uint Attributes, CreatedLow, CreatedHigh, AccessLow, AccessHigh, WrittenLow, WrittenHigh,
                Volume, SizeHigh, SizeLow, Links, IdHigh, IdLow;
        }
        [DllImport("kernel32.dll", SetLastError=true)]
        static extern bool GetFileInformationByHandle(SafeFileHandle h, out Info value);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError=true)]
        static extern bool SetFileInformationByHandle(SafeFileHandle h, int type, ref int flag, int size);

        public static string Id(SafeFileHandle handle)
        {
            Info info;
            if (!GetFileInformationByHandle(handle,out info) || (info.Attributes & 0x410)!=0 ||
                (info.IdHigh==0 && info.IdLow==0)) throw new IOException("无法识别临时文件。");
            return info.Volume.ToString("x8")+info.IdHigh.ToString("x8")+info.IdLow.ToString("x8")+
                info.CreatedHigh.ToString("x8")+info.CreatedLow.ToString("x8");
        }

        public static bool Remove(string path,string id)
        {
            using (var handle=CreateFile(path,0x10000|0x80,0,IntPtr.Zero,3,0x00200000,IntPtr.Zero))
            {
                if (handle.IsInvalid) { int err=Marshal.GetLastWin32Error(); return err==2 || err==3; }
                if (Id(handle)!=id) return false;
                int flag=1;
                return SetFileInformationByHandle(handle,4,ref flag,4);
            }
        }
    }

    internal sealed class Transfer : IDisposable
    {
        readonly Attachments store;
        readonly string journal, directory;
        readonly XElement record;
        bool published;
        bool disposed;
        public string[] Paths { get { return record.Elements("file").Select(x=>Path.Combine(directory,(string)x.Attribute("name"))).ToArray(); } }

        internal Transfer(Attachments parent, uint pid, string exe)
        {
            store=parent;
            string id="sp-"+Guid.NewGuid().ToString("N");
            long started;
            using (var p=Process.GetProcessById((int)pid)) started=p.StartTime.ToUniversalTime().Ticks;
            directory=Path.Combine(parent.DirectoryPath,id);
            journal=directory+".xml";
            Directory.CreateDirectory(directory);
            if (!Attachments.PlainDirectory(directory)) throw new IOException();
            record=new XElement("transfer",new XAttribute("pid",pid),new XAttribute("started",started),
                new XAttribute("app",exe),new XAttribute("state","writing"));
            Save();
        }

        void Save()
        {
            string pending=journal+".new";
            bool ours=false;
            try
            {
                using (var output=new FileStream(pending,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {
                    ours=true;
                    record.Save(output);
                }
                if (File.Exists(journal)) File.Replace(pending,journal,null);
                else File.Move(pending,journal);
            }
            catch
            {
                if (ours) { try { File.Delete(pending); } catch (IOException) {} }
                throw;
            }
        }

        public Stream Open(string name)
        {
            if (!Attachments.SafeName(name) || !Attachments.PlainDirectory(directory))
                throw new InvalidOperationException("文件名无效，已停止中转。");
            string path=Path.Combine(directory,name);
            if (path.Length>=260) throw new InvalidOperationException("文件名太长，请缩短文件名再试。");
            var output=new FileStream(path,FileMode.CreateNew,FileAccess.Write,FileShare.None,81920,FileOptions.SequentialScan);
            try
            {
                record.Add(new XElement("file",new XAttribute("name",name),new XAttribute("id",OwnedFile.Id(output.SafeFileHandle))));
                Save();
                return output;
            }
            catch
            {
                output.Dispose();
                var item=record.Elements("file").LastOrDefault(f=>(string)f.Attribute("name")==name);
                if (item!=null) OwnedFile.Remove(path,(string)item.Attribute("id"));
                throw;
            }
        }

        public void WriteText(string text)
        {
            string name = "长文本_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_", CultureInfo.InvariantCulture)
                + Guid.NewGuid().ToString("N").Substring(0,8) + ".txt";
            using (var file=Open(name))
            using (var writer=new StreamWriter(file,new UTF8Encoding(true,true))) writer.Write(text);
        }

        // Persist before the keystroke so an unexpected shutdown won't discard
        // a file already attached in a chat. Unsent jobs are rolled back below.
        public void Prepare()
        {
            if (!record.Elements("file").Any()) throw new InvalidOperationException("没有可粘贴的文件。");
            string[] locations=store.Folders((string)record.Attribute("app"),DateTime.UtcNow);
            foreach (var item in record.Elements("file"))
            {
                string path=Path.Combine(directory,(string)item.Attribute("name"));
                using(var input=File.OpenRead(path))
                {
                    if (OwnedFile.Id(input.SafeFileHandle)!=(string)item.Attribute("id")) throw new IOException();
                    item.SetAttributeValue("length",input.Length);
                }
                item.Elements("prior").Remove();
                try
                {
                    foreach(string existing in ChatCopies.Existing(Path.GetFileName(path),locations))
                        item.Add(new XElement("prior",existing));
                }
                catch (IOException) { item.SetAttributeValue("unverified",true); }
                catch (UnauthorizedAccessException) { item.SetAttributeValue("unverified",true); }
            }
            record.SetAttributeValue("time",DateTime.UtcNow.Ticks);
            record.SetAttributeValue("state","pending");
            Save();
        }

        public void Delivered() { published=true; }

        public void Dispose()
        {
            if (disposed) return;
            disposed=true;
            if (!published)
            {
                try { record.SetAttributeValue("state","writing"); Save(); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            store.Track(journal, !published);
        }
    }

    internal sealed class Attachments
    {
        public readonly string DirectoryPath;
        readonly HashSet<string> watched=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        readonly object gate=new object();
        readonly Func<string,DateTime,IEnumerable<string>> folders;
        readonly object cleanupLock=new object();
        public Action<string[]> Removed { get; set; }
        public Attachments(string directory) : this(directory, ChatCopies.Folders) {}
        internal Attachments(string directory, Func<string,DateTime,IEnumerable<string>> locate)
        {
            DirectoryPath=Path.GetFullPath(directory);
            folders=locate;
        }

        internal static bool PlainDirectory(string directory)
        {
            return Directory.Exists(directory) && (File.GetAttributes(directory)&FileAttributes.ReparsePoint)==0;
        }

        internal static bool SafeName(string name)
        {
            return !String.IsNullOrWhiteSpace(name) && name.IndexOfAny(Path.GetInvalidFileNameChars())<0 &&
                !name.EndsWith(".") && name.Trim()==name && name.Length<=255 &&
                !Regex.IsMatch(name,@"^(CON|PRN|AUX|NUL|COM[0-9¹²³]|LPT[0-9¹²³]|CONIN\$|CONOUT\$) *(?:\.|$)",RegexOptions.IgnoreCase);
        }

        public Transfer Begin(uint pid,string exe)
        {
            Directory.CreateDirectory(DirectoryPath);
            if (!PlainDirectory(DirectoryPath)) throw new IOException();
            return new Transfer(this,pid,exe);
        }

        public int Count { get { lock(gate) return watched.Count; } }
        internal string[] Folders(string app,DateTime time)
        {
            try { return folders(app,time).ToArray(); }
            catch (Exception) { return new string[0]; }
        }
        internal void Track(string journal,bool discard)
        {
            lock(gate) watched.Add(journal);
            if (discard) SweepOne(journal,true);
        }

        // Called once before enabling the hook. A half-transferred job never
        // reached the destination. Pending jobs survive restarts of this app.
        public void Recover()
        {
            try
            {
                if (!PlainDirectory(DirectoryPath)) return;
                foreach(string path in Directory.EnumerateFiles(DirectoryPath,"sp-*.xml"))
                    if (Regex.IsMatch(Path.GetFileName(path),@"^sp-[a-f0-9]{32}\.xml$"))
                        lock(gate) watched.Add(path);
            }
            catch (IOException) {}
            catch (UnauthorizedAccessException) {}
        }

        public void Cleanup(bool manual=false)
        {
            if (!Monitor.TryEnter(cleanupLock,manual?30000:0)) return;
            try
            {
                string[] paths;
                lock(gate) paths=watched.ToArray();
                foreach (string path in paths) SweepOne(path,manual);
            }
            finally { Monitor.Exit(cleanupLock); }
        }

        static bool Gone(int pid,long started)
        {
            try { using(var proc=Process.GetProcessById(pid)) return proc.HasExited || proc.StartTime.ToUniversalTime().Ticks!=started; }
            catch (ArgumentException) { return true; }
            catch (InvalidOperationException) { return true; }
            catch (System.ComponentModel.Win32Exception) { return false; }
        }

        void SweepOne(string journal,bool manual)
        {
            try
            {
                if (!PlainDirectory(DirectoryPath) || (File.GetAttributes(journal)&FileAttributes.ReparsePoint)!=0 ||
                    new FileInfo(journal).Length>8*1024*1024) return;
                string dir=Path.ChangeExtension(journal,null);
                if (Directory.Exists(dir) && !PlainDirectory(dir)) return;
                var record=XElement.Load(journal);
                if (record.Name!="transfer") return;
                string kind=(string)record.Attribute("state");
                if (kind!="writing" && kind!="pending") return;
                bool done=manual || kind=="writing" || Gone((int)record.Attribute("pid"),(long)record.Attribute("started"));
                var time=new DateTime((long?)record.Attribute("time")??0,DateTimeKind.Utc);
                var files=record.Elements("file").ToList();
                if (files.Count>100 || files.Any(f=>!SafeName((string)f.Attribute("name")))) return;
                string[] paths=files.Select(f=>Path.Combine(dir,(string)f.Attribute("name"))).ToArray();
                if (!done)
                {
                    if ((DateTime.UtcNow-time).TotalSeconds<1) return;
                    string[] locations=Folders((string)record.Attribute("app"),time);
                    if (locations.Length==0 || files.Any(item=>item.Attribute("unverified")!=null)) return;
                    // Skip the byte comparison for large early files when the
                    // tail of a multi-file transfer has not arrived yet.
                    if (paths.Length>1)
                    {
                        for (int i=0;i<paths.Length;i++)
                        {
                            if (!File.Exists(paths[i])) continue;
                            long expected=(long)files[i].Attribute("length");
                            if (!ChatCopies.Candidates(Path.GetFileName(paths[i]),locations)
                                .Any(candidate=>new FileInfo(candidate).Length==expected)) return;
                        }
                    }
                    // Check the whole set before deleting any part of a selection.
                    for(int i=0;i<files.Count;i++)
                    {
                        if (!File.Exists(paths[i])) continue;
                        if (!ChatCopies.Confirmed(paths[i],(string)files[i].Attribute("id"),
                            (long)files[i].Attribute("length"),locations,new HashSet<string>(
                                files[i].Elements("prior").Select(x=>x.Value),StringComparer.OrdinalIgnoreCase))) return;
                    }
                }
                bool complete=true;
                for (int i=0;i<files.Count;i++)
                    complete &= OwnedFile.Remove(paths[i],(string)files[i].Attribute("id"));
                if (!complete) return;
                if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
                File.Delete(journal);
                lock(gate) watched.Remove(journal);
                Action<string[]> onRemoved=Removed;
                if (onRemoved!=null) onRemoved(paths);
            }
            catch (Exception) { /* Busy, changed or corrupt job: leave it alone. */ }
        }
    }
}
