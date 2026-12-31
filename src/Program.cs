using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

[assembly: AssemblyTitle("智能粘贴")]
[assembly: AssemblyProduct("智能粘贴")]
[assembly: AssemblyDescription("长文本转 TXT、远程文件中转与临时附件清理")]
[assembly: AssemblyVersion("1.1.4.0")]
[assembly: AssemblyFileVersion("1.1.4.0")]

namespace SmartPaste
{
    internal sealed class Program : IDisposable
    {
        readonly Application app = new Application { ShutdownMode=ShutdownMode.OnExplicitShutdown };
        readonly Attachments files = new Attachments(Path.Combine(Settings.Root,"Attachments"));
        readonly DispatcherTimer purge = new DispatcherTimer { Interval=TimeSpan.FromSeconds(2) };
        readonly DispatcherTimer saver = new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(280) };
        readonly Forms.NotifyIcon tray = new Forms.NotifyIcon();
        readonly Forms.ToolStripMenuItem toggle = new Forms.ToolStripMenuItem();
        readonly Forms.ToolStripMenuItem abort = new Forms.ToolStripMenuItem("取消文件中转");
        readonly Forms.ToolStripMenuItem lastTransfer = new Forms.ToolStripMenuItem {Visible=false,Enabled=false};
        readonly Forms.ToolStripMenuItem clear = new Forms.ToolStripMenuItem("清理临时附件…");
        readonly DispatcherTimer progressTimer = new DispatcherTimer { Interval=TimeSpan.FromMilliseconds(800) };
        string status;
        readonly Forms.ContextMenuStrip menu = new Forms.ContextMenuStrip();
        Settings settings;
        Preferences preferences;
        Keyboard keyboard;
        RegisteredWaitHandle reopen;
        bool dirty, disposed, showing;
        int showQueued;

        [STAThread]
        static int Main(string[] args)
        {
            try
            {
                bool first;
                string channel=@"Local\SmartPaste.Settings.1B66F3A3"+(Environment.UserInteractive?"":".Headless");
                using (var opened = new EventWaitHandle(false,EventResetMode.AutoReset,channel,out first))
                {
                    if (!first) { opened.Set(); return 0; }
                    using (var program=new Program()) program.Run(opened,Array.IndexOf(args,"--tray")>=0);
                }
                return 0;
            }
            catch (Exception e)
            {
                MessageBox.Show("智能粘贴启动或运行失败。\n"+e.GetBaseException().Message,
                    "智能粘贴",MessageBoxButton.OK,MessageBoxImage.Error);
                return 1;
            }
        }

        void Run(EventWaitHandle opened,bool trayOnly)
        {
            try { settings=Settings.Load(Settings.Config); }
            catch (Exception)
            {
                settings=new Settings { Enabled=false };
                string backup=Settings.Config+"."+DateTime.Now.ToString("yyyyMMddHHmmss")+".bak";
                File.Copy(Settings.Config,backup,false);
                trayOnly=false;
                MessageBox.Show("设置文件读取失败，已保留备份。请检查设置后重新启用。","智能粘贴");
            }
            app.Resources=(ResourceDictionary)Preferences.Load("Styles");
            files.Recover();
            keyboard=new Keyboard(new Rules(settings),files,Alert);
            keyboard.Progress=Progress;
            keyboard.Report=delegate(string message) {
                app.Dispatcher.BeginInvoke(new Action(delegate {
                    if (disposed) return;
                    lastTransfer.Text=message;
                    lastTransfer.Visible=true;
                }));
            };
            progressTimer.Tick+=delegate {
                progressTimer.Stop();
                if (keyboard.IsReceiving)
                    tray.ShowBalloonTip(2500,"正在中转远程文件","可右键托盘图标查看进度或取消。",Forms.ToolTipIcon.Info);
            };
            saver.Tick += delegate { Save(); };
            tray.Icon=Icon.ExtractAssociatedIcon(Assembly.GetExecutingAssembly().Location);
            menu.Items.Add(lastTransfer);
            menu.Items.Add("打开设置",null,delegate { RequestShow(); });
            toggle.Click += delegate {
                settings.Enabled=!settings.Enabled;
                if (preferences!=null) preferences.Sync();
                Changed();
            };
            menu.Items.Add(toggle);
            abort.Click+=delegate { keyboard.Cancel(); };
            menu.Items.Add(abort);
            clear.Click+=delegate {
                if (MessageBox.Show("请确认附件均已用完。清理后，尚未发送的附件可能需要重新粘贴。",
                    "清理临时附件",MessageBoxButton.OKCancel,MessageBoxImage.Warning,MessageBoxResult.Cancel)==MessageBoxResult.OK)
                    ThreadPool.QueueUserWorkItem(delegate { files.Cleanup(true); });
            };
            menu.Items.Add(clear);
            menu.Opening+=delegate {
                abort.Visible=keyboard.IsReceiving;
                clear.Enabled=files.Count>0 && !keyboard.IsReceiving;
            };
            menu.Items.Add("打开临时文件夹",null,delegate {
                try
                {
                    Directory.CreateDirectory(files.DirectoryPath);
                    Process.Start("explorer.exe","\""+files.DirectoryPath+"\"");
                }
                catch (Exception) { Alert("未能打开临时文件夹。"); }
            });
            menu.Items.Add(new Forms.ToolStripSeparator());
            menu.Items.Add("退出",null,delegate { app.Dispatcher.BeginInvoke(new Action(Exit)); });
            tray.ContextMenuStrip=menu;
            tray.MouseClick += delegate(object sender,Forms.MouseEventArgs e) { if(e.Button==Forms.MouseButtons.Left) RequestShow(); };
            tray.MouseDoubleClick += delegate(object sender,Forms.MouseEventArgs e) { if(e.Button==Forms.MouseButtons.Left) RequestShow(); };
            Refresh();
            tray.Visible=true;
            reopen=ThreadPool.RegisterWaitForSingleObject(opened,delegate {
                RequestShow();
            },null,Timeout.Infinite,false);
            purge.Tick += delegate { Clean(); };
            purge.Start();
            Clean();
            app.SessionEnding += delegate { Dispose(); };
            if (!trayOnly) Show();
            app.Run();
        }

        void Clean() { if(files.Count!=0) ThreadPool.QueueUserWorkItem(delegate { files.Cleanup(); }); }

        void Progress(long done,long total)
        {
            app.Dispatcher.BeginInvoke(new Action(delegate {
                if (disposed) return;
                if(done<0)
                {
                    progressTimer.Stop();
                    status=null;
                    Refresh();
                    return;
                }
                if(status==null) progressTimer.Start();
                status=total>0 ? (done*100/total).ToString()+"%" : (done/1048576.0).ToString("F1")+" MB";
                tray.Text="智能粘贴  ·  正在中转 "+status;
                abort.Text="取消文件中转   "+status;
            }));
        }

        void RequestShow()
        {
            if (disposed || Interlocked.CompareExchange(ref showQueued,1,0)!=0) return;
            app.Dispatcher.BeginInvoke(new Action(delegate {
                Interlocked.Exchange(ref showQueued,0);
                Show();
            }));
        }

        void Show()
        {
            if (disposed || showing) return;
            showing=true;
            try
            {
                if (preferences==null) preferences=new Preferences(settings,Changed);
                preferences.Show();
            }
            finally { showing=false; }
        }

        void Alert(string description)
        {
            app.Dispatcher.BeginInvoke(new Action(delegate {
                if (!disposed) tray.ShowBalloonTip(3500,"智能粘贴",description,Forms.ToolTipIcon.Warning);
            }));
        }

        void Refresh()
        {
            tray.Text=settings.Enabled ? "智能粘贴  ·  已启用" : "智能粘贴  ·  已暂停";
            toggle.Text=settings.Enabled ? "暂停转换" : "启用转换";
        }

        void Changed()
        {
            keyboard.Update(new Rules(settings));
            Refresh();
            dirty=true;
            saver.Stop();
            saver.Start();
        }

        void Save()
        {
            saver.Stop();
            if (!dirty) return;
            try { settings.Save(Settings.Config); dirty=false; }
            catch (Exception) { Alert("设置暂时只对本次运行生效，请检查本地文件夹权限。"); }
        }

        void Exit()
        {
            if (disposed) return;
            if (preferences!=null) preferences.Close();
            Dispose();
            app.Shutdown();
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed=true;
            purge.Stop();
            progressTimer.Stop();
            Save();
            if (reopen!=null) reopen.Unregister(null);
            if (keyboard!=null) keyboard.Dispose();
            tray.Visible=false;
            if (tray.Icon!=null) tray.Icon.Dispose();
            tray.Dispose();
            menu.Dispose();
        }
    }
}
