using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace SmartPaste
{
    internal sealed class Target
    {
        public string Name;
        public string File;
        public bool Active;
        public string IconPath;
        public bool BuiltIn;

        public Target(string name, string file, bool active, bool builtIn, string iconPath)
        {
            Name = name;
            File = file;
            Active = active;
            BuiltIn = builtIn;
            IconPath = iconPath;
        }

        public bool Matches(string exe)
        {
            return String.Equals(File, exe, StringComparison.OrdinalIgnoreCase) ||
                (BuiltIn && File == "Weixin.exe" && String.Equals(exe, "WeChat.exe", StringComparison.OrdinalIgnoreCase));
        }

        public static string Normalize(string input)
        {
            string name = (input ?? "").Trim().Trim('"').Trim();
            if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                name == "." || name == ".." || name.EndsWith(".")) return null;
            if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name += ".exe";
            return name.Length <= 255 && name.Length > 4 ? name : null;
        }
    }

    // Immutable snapshots are shared with the keyboard thread.
    internal sealed class Rules
    {
        public readonly bool Enabled;
        public readonly bool Remote;
        public readonly bool Text;
        public readonly int Characters;
        public readonly int Lines;
        readonly HashSet<string> apps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        public Rules(Settings s)
        {
            Enabled = s.Enabled;
            Remote = s.Remote;
            Text = s.Text;
            Characters = s.Characters;
            Lines = s.Lines;
            foreach (Target t in s.Apps.Where(t => t.Active))
            {
                apps.Add(t.File);
                if (t.Matches("WeChat.exe")) apps.Add("WeChat.exe");
            }
        }

        public bool Applies(string exe) { return Enabled && apps.Contains(exe); }

        public bool LongText(string text)
        {
            if (!Enabled || !Text || String.IsNullOrEmpty(text)) return false;
            int lines = 1, characters = 0;
            for (int i = 0; i < text.Length; ++i)
            {
                char c = text[i];
                if (c == '\r' || c == '\n')
                {
                    ++lines;
                    if (c == '\r' && i+1 < text.Length && text[i+1] == '\n') ++i;
                }
                else if (Char.IsSurrogatePair(text, i)) ++i;
                ++characters;
                if ((Characters > 0 && characters > Characters) || (Lines > 0 && lines > Lines))
                    return true;
            }
            return false;
        }
    }

    internal sealed class Settings
    {
        public static readonly string Root = Environment.UserInteractive ? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SmartPaste") :
            Path.Combine(AppDomain.CurrentDomain.BaseDirectory,"isolated");
        public static readonly string Config = Path.Combine(Root, "settings.xml");
        public bool Enabled = true;
        public bool Remote = true;
        public bool Text = true;
        public int Characters = 1000;
        public int Lines = 30;
        public readonly List<Target> Apps = new List<Target> {
            new Target("微信", "Weixin.exe", true, true, null),
            new Target("企业微信", "WXWork.exe", false, true, null),
            new Target("QQ", "QQ.exe", false, true, null),
            new Target("飞书", "Feishu.exe", false, true, null),
            new Target("钉钉", "DingTalk.exe", false, true, null)
        };

        public Target Find(string file) { return Apps.Find(t => t.Matches(file)); }

        public static bool ValidLimits(int chars, int lines)
        {
            return chars >= 0 && lines >= 0 && chars <= 9999999 && lines <= 9999999 && (chars > 0 || lines > 0);
        }

        public static Settings Load(string path)
        {
            Settings result = new Settings();
            if (!File.Exists(path)) return result;
            XElement root = XElement.Load(path);
            int c = (int)root.Attribute("characters"), l = (int)root.Attribute("lines");
            if (root.Name != "settings" || !ValidLimits(c,l)) throw new InvalidDataException("无效的转换条件");
            result.Enabled = (bool)root.Attribute("enabled");
            result.Remote = (bool?)root.Attribute("remote") ?? true;
            result.Text = (bool?)root.Attribute("text") ?? true;
            result.Characters = c;
            result.Lines = l;
            foreach (XElement item in root.Elements("app"))
            {
                string file = Target.Normalize((string)item.Attribute("exe"));
                if (file == null) continue;
                bool active = (bool?)item.Attribute("enabled") ?? false;
                Target target = result.Find(file);
                if (target == null)
                {
                    string name = (string)item.Attribute("name");
                    if (String.IsNullOrWhiteSpace(name)) name = Path.GetFileNameWithoutExtension(file);
                    target = new Target(name, file, active, false, null);
                    result.Apps.Add(target);
                }
                target.Active = active;
                target.IconPath = (string)item.Attribute("icon");
            }
            return result;
        }

        public void Save(string path)
        {
            if (!ValidLimits(Characters, Lines)) throw new InvalidDataException();
            XElement config = new XElement("settings", new XAttribute("enabled", Enabled),
                new XAttribute("remote", Remote), new XAttribute("text", Text),
                new XAttribute("characters", Characters), new XAttribute("lines", Lines),
                Apps.Select(t => new XElement("app", new XAttribute("name", t.Name),
                    new XAttribute("exe", t.File), new XAttribute("enabled", t.Active),
                    String.IsNullOrEmpty(t.IconPath) ? null : new XAttribute("icon",t.IconPath))));
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                config.Save(temp);
                if (File.Exists(path)) File.Replace(temp, path, null);
                else File.Move(temp, path);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
    }
}
