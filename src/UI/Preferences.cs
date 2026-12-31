using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace SmartPaste
{
    internal static class Login
    {
        const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run";
        const string Value = "SmartPaste.TextToFile";
        public static bool Enabled
        {
            get { using (var k = Registry.CurrentUser.OpenSubKey(Key)) return k != null && k.GetValue(Value) != null; }
            set
            {
                using (var k = Registry.CurrentUser.CreateSubKey(Key))
                {
                    if (value) k.SetValue(Value, "\"" + Assembly.GetExecutingAssembly().Location + "\" --tray");
                    else k.DeleteValue(Value, false);
                }
            }
        }
    }

    internal sealed class Preferences
    {
        readonly Settings settings;
        readonly Action changed;
        readonly CheckBox master;
        readonly TextBox chars, lines;
        readonly TextBlock hint;
        readonly StackPanel rows;
        readonly string hintText;
        public readonly Window Window;
        Window adding;
        bool valid = true;
        bool quitting;
        bool showing;

        public static object Load(string name)
        {
            using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name+".xaml"))
                return XamlReader.Load(stream);
        }

        public Preferences(Settings initial, Action update)
        {
            settings = initial;
            changed = update;
            Window = (Window)Load("Main");
            Window.Height = Math.Min(Window.Height, SystemParameters.WorkArea.Height);
            chars = (TextBox)Window.FindName("Chars");
            lines = (TextBox)Window.FindName("Lines");
            hint = (TextBlock)Window.FindName("Hint");
            hintText = hint.Text;
            rows = (StackPanel)Window.FindName("Rows");
            master = (CheckBox)Window.FindName("Master");
            chars.Text = settings.Characters.ToString();
            lines.Text = settings.Lines.ToString();
            foreach (var box in new [] {chars,lines})
            {
                box.TextChanged += delegate { ReadLimits(); };
                box.GotKeyboardFocus += delegate { box.SelectAll(); };
                box.PreviewTextInput += delegate(object s, TextCompositionEventArgs e) {
                    e.Handled = !e.Text.All(c => c>='0' && c<='9');
                };
            }
            Sync();
            RoutedEventHandler setMaster = delegate {
                if (settings.Enabled == (master.IsChecked == true)) return;
                settings.Enabled = master.IsChecked == true;
                Sync();
                changed();
            };
            master.Checked += setMaster;
            master.Unchecked += setMaster;
            var textSwitch=(CheckBox)Window.FindName("EnableText");
            var remoteSwitch=(CheckBox)Window.FindName("EnableRemote");
            var limits=(Grid)Window.FindName("Thresholds");
            limits.IsEnabled=settings.Text;
            limits.Opacity=settings.Text?1:0.5;
            textSwitch.IsChecked=settings.Text;
            remoteSwitch.IsChecked=settings.Remote;
            RoutedEventHandler changeFormats=delegate {
                settings.Text=textSwitch.IsChecked==true;
                settings.Remote=remoteSwitch.IsChecked==true;
                limits.IsEnabled=settings.Text;
                limits.Opacity=settings.Text?1:0.5;
                changed();
            };
            textSwitch.Checked+=changeFormats;
            textSwitch.Unchecked+=changeFormats;
            remoteSwitch.Checked+=changeFormats;
            remoteSwitch.Unchecked+=changeFormats;
            var login = (CheckBox)Window.FindName("Login");
            try { login.IsChecked = Login.Enabled; }
            catch (Exception) { login.IsEnabled = false; }
            bool restoring=false;
            RoutedEventHandler setLogin = delegate {
                if (restoring) return;
                try { Login.Enabled = login.IsChecked == true; }
                catch (Exception) {
                    restoring = true;
                    login.IsChecked = login.IsChecked != true;
                    restoring = false;
                    MessageBox.Show(Window, "系统未允许修改登录启动项。", "智能粘贴");
                }
            };
            login.Checked += setLogin;
            login.Unchecked += setLogin;
            ((Button)Window.FindName("Add")).Click += delegate { Add(); };
            ((Button)Window.FindName("Done")).Click += delegate { Hide(); };
            Window.Closing += delegate(object sender, System.ComponentModel.CancelEventArgs e) {
                if (!quitting) { e.Cancel = true; Hide(); }
            };
            Window.PreviewKeyDown += delegate(object sender,KeyEventArgs e) {
                if (e.Key == Key.Escape) { e.Handled=true; Hide(); }
            };
            RenderApps();
        }

        public void Sync()
        {
            master.IsChecked = settings.Enabled;
            ((TextBlock)Window.FindName("State")).Text = settings.Enabled ? "已启用" : "已暂停";
        }

        void ReadLimits()
        {
            int a=0,b=0;
            valid = Int32.TryParse(chars.Text,NumberStyles.None,CultureInfo.InvariantCulture,out a)
                && Int32.TryParse(lines.Text,NumberStyles.None,CultureInfo.InvariantCulture,out b) && Settings.ValidLimits(a,b);
            hint.Foreground = valid ? (Brush)Application.Current.FindResource("Quiet") : Brushes.Firebrick;
            hint.Text = valid ? hintText : "请填写非负整数，字符数和行数至少一项大于 0。";
            if (valid && (settings.Characters != a || settings.Lines != b))
            {
                settings.Characters=a;
                settings.Lines=b;
                changed();
            }
        }

        public void Show()
        {
            if (showing || quitting) return;
            showing = true;
            try
            {
                if (adding != null)
                {
                    if (adding.IsVisible) adding.Activate();
                    return;
                }
                if (!Window.IsVisible) Window.Show();
                if (Window.WindowState == WindowState.Minimized) Window.WindowState = WindowState.Normal;
                Window.Activate();
            }
            finally { showing = false; }
        }

        void Hide()
        {
            if (!valid)
            {
                int a=settings.Characters, b=settings.Lines;
                chars.Text=a.ToString();
                lines.Text=b.ToString();
            }
            Window.Hide();
        }

        public void Close()
        {
            quitting=true;
            if (adding!=null) adding.Close();
            Window.Close();
        }

        static string RunningPath(Target t)
        {
            if (!String.IsNullOrEmpty(t.IconPath)) return t.IconPath;
            foreach (var name in t.File=="Weixin.exe" ? new [] {"Weixin","WeChat"} :
                new [] {Path.GetFileNameWithoutExtension(t.File)})
            {
                string path=null;
                foreach (var proc in Process.GetProcessesByName(name))
                    using (proc) if (path==null) path=Input.Image((uint)proc.Id);
                if (!String.IsNullOrEmpty(path)) return path;
            }
            return null;
        }

        static FrameworkElement AppIcon(Target t)
        {
            try
            {
                string path = RunningPath(t);
                if (path!=null && path.Length>3 && path[1]==':' && path[2]=='\\' &&
                    t.Matches(Path.GetFileName(path)) && new DriveInfo(path.Substring(0,1)).DriveType == DriveType.Fixed && File.Exists(path))
                {
                    using (var icon=System.Drawing.Icon.ExtractAssociatedIcon(path))
                    {
                        var img=Imaging.CreateBitmapSourceFromHIcon(icon.Handle,Int32Rect.Empty,BitmapSizeOptions.FromEmptyOptions());
                        img.Freeze();
                        return new Image { Source=img, Width=25, Height=25, VerticalAlignment=VerticalAlignment.Center };
                    }
                }
            }
            catch (Exception) { }
            var badge = new Border { Width=25,Height=25,CornerRadius=new CornerRadius(7),
                Background=new SolidColorBrush(Color.FromRgb(231,238,255)), VerticalAlignment=VerticalAlignment.Center };
            badge.Child=new TextBlock { Text=StringInfo.GetNextTextElement(t.Name), HorizontalAlignment=HorizontalAlignment.Center,
                VerticalAlignment=VerticalAlignment.Center, FontWeight=FontWeights.SemiBold, FontSize=13,
                Foreground=(Brush)Application.Current.FindResource("Blue") };
            return badge;
        }

        void RenderApps()
        {
            rows.Children.Clear();
            foreach (var t in settings.Apps)
            {
                var row = new DockPanel { Margin=new Thickness(18,0,15,0),Height=49, LastChildFill=true };
                CheckBox toggle = new CheckBox { IsChecked=t.Active, Style=(Style)Application.Current.FindResource("Switch") };
                System.Windows.Automation.AutomationProperties.SetName(toggle,t.Name);
                RoutedEventHandler setTarget = delegate { t.Active=toggle.IsChecked==true; changed(); };
                toggle.Checked += setTarget;
                toggle.Unchecked += setTarget;
                DockPanel.SetDock(toggle,Dock.Right);
                row.Children.Add(toggle);
                if (!t.BuiltIn)
                {
                    var remove = new Button { Content="移除", Height=26, FontSize=12, Padding=new Thickness(6,0,6,0),
                        Margin=new Thickness(8,0,10,0), Foreground=(Brush)Application.Current.FindResource("Quiet") };
                    remove.Click += delegate {
                        settings.Apps.Remove(t);
                        RenderApps();
                        changed();
                    };
                    DockPanel.SetDock(remove,Dock.Right);
                    row.Children.Add(remove);
                }
                FrameworkElement icon = AppIcon(t);
                icon.Margin=new Thickness(0,0,12,0);
                row.Children.Add(icon);
                var name = new TextBlock {Text=t.Name,ToolTip=t.Name, MinWidth=82, MaxWidth=146, Margin=new Thickness(0,0,12,0)};
                row.Children.Add(name);
                string fileText = t.File == "Weixin.exe" ? "Weixin.exe  /  WeChat.exe" : t.File;
                var file = new TextBlock { Text=fileText, ToolTip=fileText, FontFamily=new FontFamily("Segoe UI"),
                    FontSize=13, Foreground=(Brush)Application.Current.FindResource("Quiet"), Margin=new Thickness(0,0,8,0) };
                row.Children.Add(file);
                var line = new Border { BorderBrush=new SolidColorBrush(Color.FromRgb(237,240,246)),
                    BorderThickness=new Thickness(0,rows.Children.Count==0?0:1,0,0), Child=row };
                rows.Children.Add(line);
            }
        }

        static Dictionary<string,string> Programs()
        {
            var list=new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            int self=Process.GetCurrentProcess().Id;
            foreach (Process p in Process.GetProcesses())
            {
                using(p)
                {
                    try
                    {
                        if (p.Id==self || p.MainWindowHandle==IntPtr.Zero) continue;
                        string path=Input.Image((uint)p.Id);
                        if (!String.IsNullOrEmpty(path) && path.EndsWith(".exe",StringComparison.OrdinalIgnoreCase))
                            list[Path.GetFileName(path)]=path;
                    }
                    catch (InvalidOperationException) { }
                    catch (System.ComponentModel.Win32Exception) { }
                }
            }
            return list;
        }

        void Add()
        {
            if (adding != null)
            {
                if (adding.IsVisible) adding.Activate();
                return;
            }
            Window dialog = (Window)Load("Add");
            adding=dialog;
            try
            {
                dialog.Owner=Window;
                var combo=(ComboBox)dialog.FindName("Process");
                var info=(TextBlock)dialog.FindName("Info");
                var paths=Programs();
                combo.ItemsSource=paths.Keys.OrderBy(s=>s).ToList();
                ((Button)dialog.FindName("Browse")).Click += delegate {
                    var browser=new OpenFileDialog { Title="选择应用程序",Filter="应用程序 (*.exe)|*.exe",CheckFileExists=true };
                    if (browser.ShowDialog(dialog)!=true) return;
                    string file=Path.GetFileName(browser.FileName);
                    paths[file]=browser.FileName;
                    combo.Text=file;
                };
                Target added=null;
                ((Button)dialog.FindName("Ok")).Click += delegate {
                    string file=Target.Normalize(combo.Text);
                    if (file==null || String.Equals(file,Path.GetFileName(Assembly.GetExecutingAssembly().Location),StringComparison.OrdinalIgnoreCase))
                    {
                        info.Text="请选择其他软件，或填写有效的进程名。";
                        info.Foreground=Brushes.Firebrick;
                        return;
                    }
                    added=settings.Find(file);
                    if (added==null)
                    {
                        string path;
                        paths.TryGetValue(file,out path);
                        string name=Path.GetFileNameWithoutExtension(file);
                        added=new Target(name,file,true,false,path);
                        settings.Apps.Add(added);
                    }
                    added.Active=true;
                    dialog.DialogResult=true;
                };
                dialog.ContentRendered += delegate { combo.Focus(); };
                if (quitting) return;
                if (dialog.ShowDialog()==true)
                {
                    RenderApps();
                    changed();
                    int index=settings.Apps.IndexOf(added);
                    rows.UpdateLayout();
                    ((FrameworkElement)rows.Children[index]).BringIntoView();
                }
            }
            finally { adding=null; }
        }
    }
}
