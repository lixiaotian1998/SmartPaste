using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace SmartPaste
{
    internal static class ChatCopies
    {
        static readonly object gate=new object();
        static DateTime refresh;
        static string[] directories=new string[0];

        static bool Local(string path)
        {
            return !String.IsNullOrEmpty(path) && path.Length>=3 && path[1]==':' && path[2]=='\\' &&
                Char.IsLetter(path[0]) && new DriveInfo(path.Substring(0,1)).DriveType==DriveType.Fixed && Directory.Exists(path);
        }

        static string[] Discover()
        {
            var roots=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var found=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            roots.Add(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            string config=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),"Tencent","xwechat","config");
            try
            {
                if (Local(config))
                {
                    foreach(string ini in Directory.EnumerateFiles(config,"*.ini").Take(24))
                    {
                        if (new FileInfo(ini).Length>1024 || (File.GetAttributes(ini)&FileAttributes.ReparsePoint)!=0) continue;
                        string root=File.ReadAllText(ini).Trim().TrimEnd('\0');
                        if (Local(root)) roots.Add(root);
                    }
                }
                string legacy=Registry.GetValue(@"HKEY_CURRENT_USER\Software\Tencent\WeChat","FileSavePath",null) as string;
                if (Local(legacy)) roots.Add(legacy);
            }
            catch (Exception) {}
            foreach(string basePath in roots)
                foreach(string folder in new[]{"xwechat_files","WeChat Files"})
                {
                    try
                    {
                        string root=String.Equals(Path.GetFileName(basePath),folder,StringComparison.OrdinalIgnoreCase)?
                            basePath:Path.Combine(basePath,folder);
                        if(!Local(root)) continue;
                        foreach (string profile in Directory.EnumerateDirectories(root))
                        {
                            string path=folder=="xwechat_files"?Path.Combine(profile,"msg","file"):
                                Path.Combine(profile,"FileStorage","File");
                            if (Attachments.PlainDirectory(path)) found.Add(path);
                        }
                    }
                    catch(Exception) {}
                }
            return found.ToArray();
        }

        public static IEnumerable<string> Folders(string exe, DateTime when)
        {
            if (String.Equals(exe,"QQ.exe",StringComparison.OrdinalIgnoreCase))
            {
                var qq=new List<string>();
                string root=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),"Tencent Files");
                if(!Local(root)) return qq;
                foreach(string user in Directory.EnumerateDirectories(root))
                {
                    if(!Regex.IsMatch(Path.GetFileName(user),@"^\d{4,15}$")) continue;
                    foreach(string path in new[]{Path.Combine(user,"nt_qq","nt_data","File"),Path.Combine(user,"FileRecv")})
                    {
                        if(!Attachments.PlainDirectory(path)) continue;
                        qq.Add(path);
                        string month=Path.Combine(path,DateTime.Now.ToString("yyyy-MM",CultureInfo.InvariantCulture));
                        if(Attachments.PlainDirectory(month)) qq.Add(month);
                    }
                }
                return qq;
            }
            if (!String.Equals(exe,"Weixin.exe",StringComparison.OrdinalIgnoreCase) &&
                !String.Equals(exe,"WeChat.exe",StringComparison.OrdinalIgnoreCase)) return new string[0];
            lock(gate)
            {
                if (DateTime.UtcNow>=refresh)
                {
                    directories=Discover();
                    refresh=DateTime.UtcNow.AddMinutes(2);
                }
                string[] months={when.ToLocalTime().ToString("yyyy-MM",CultureInfo.InvariantCulture),
                    DateTime.Now.ToString("yyyy-MM",CultureInfo.InvariantCulture)};
                return directories.SelectMany(path=>months.Distinct().Select(month=>Path.Combine(path,month)))
                    .Where(Attachments.PlainDirectory).ToArray();
            }
        }

        // Only consider the exact file or its numbered duplicates in an app's
        // attachment store. No chat history, logs or message database access.
        public static IEnumerable<string> Candidates(string name,string[] locations)
        {
            string stem=Path.GetFileNameWithoutExtension(name);
            string ext=Path.GetExtension(name);
            foreach (string folder in locations)
            {
                string path=Path.Combine(folder,name);
                if (File.Exists(path)) yield return path;
                else if (!File.Exists(Path.Combine(folder,stem+"(1)"+ext)) &&
                    !File.Exists(Path.Combine(folder,stem+" (1)"+ext))) continue;
                if (stem.Length==0) continue;
                foreach (string match in Directory.EnumerateFiles(folder,stem+"*"+ext).Take(80))
                {
                    string item=Path.GetFileName(match);
                    if (item.Length<=name.Length || !item.StartsWith(stem,StringComparison.OrdinalIgnoreCase) ||
                        !item.EndsWith(ext,StringComparison.OrdinalIgnoreCase)) continue;
                    if (Regex.IsMatch(item.Substring(stem.Length,item.Length-name.Length),@"^ ?\(\d+\)$")) yield return match;
                }
            }
        }

        static string Key(string path,FileStream input)
        {
            return OwnedFile.Id(input.SafeFileHandle)+":"+Path.GetFileName(path);
        }

        public static string[] Existing(string name,string[] locations)
        {
            var keys=new List<string>();
            foreach(string path in Candidates(name,locations))
            {
                try
                {
                    if ((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0) continue;
                    using(var input=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete))
                        keys.Add(Key(path,input));
                }
                catch(IOException) { keys.Add("*"+Path.GetFileName(path)); }
                catch(UnauthorizedAccessException) { keys.Add("*"+Path.GetFileName(path)); }
            }
            return keys.ToArray();
        }

        public static bool Confirmed(string path,string id,long length,string[] locations,HashSet<string> previous)
        {
            if ((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0) return false;
            foreach (string copy in Candidates(Path.GetFileName(path),locations))
            {
                try
                {
                    if ((File.GetAttributes(copy)&FileAttributes.ReparsePoint)!=0 ||
                        new FileInfo(copy).Length!=length || previous.Contains("*"+Path.GetFileName(copy))) continue;
                    using(var a=File.OpenRead(path))
                    using(var b=File.OpenRead(copy))
                    {
                        if (a.Length!=length || b.Length!=length || OwnedFile.Id(a.SafeFileHandle)!=id ||
                            previous.Contains(Key(copy,b))) continue;
                        if (id==OwnedFile.Id(b.SafeFileHandle) || Equal(a,b)) return true;
                    }
                }
                catch(IOException) {}
                catch(UnauthorizedAccessException) {}
            }
            return false;
        }

        [System.Runtime.InteropServices.DllImport("msvcrt.dll",CallingConvention=System.Runtime.InteropServices.CallingConvention.Cdecl)]
        static extern int memcmp(byte[] a,byte[] b,UIntPtr size);

        static bool Equal(Stream first,Stream second)
        {
            byte[] a=new byte[131072], b=new byte[131072];
            int amount;
            while((amount=first.Read(a,0,a.Length))!=0)
            {
                int offset=0;
                while(offset<amount)
                {
                    int n=second.Read(b,offset,amount-offset);
                    if(n==0) return false;
                    offset+=n;
                }
                if(memcmp(a,b,(UIntPtr)amount)!=0) return false;
            }
            return second.ReadByte()==-1;
        }
    }
}
