using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace SmartPaste
{
    internal static class Input
    {
        public delegate IntPtr Callback(int code, IntPtr message, IntPtr key);
        [DllImport("user32.dll", SetLastError=true)]
        public static extern IntPtr SetWindowsHookEx(int type, Callback function, IntPtr module, uint thread);
        [DllImport("user32.dll")] public static extern bool UnhookWindowsHookEx(IntPtr handle);
        [DllImport("user32.dll")] public static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr msg, IntPtr key);
        [DllImport("kernel32.dll")] public static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll")] static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
        [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, StringBuilder name, int count);
        [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
        [DllImport("kernel32.dll")] static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
        [DllImport("kernel32.dll", CharSet=CharSet.Unicode)] static extern bool QueryFullProcessImageName(IntPtr handle, uint flags, StringBuilder path, ref int length);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr handle);
        [DllImport("user32.dll")] static extern uint SendInput(uint count, KeyInput[] data, int size);
        [DllImport("user32.dll")] static extern bool GetLastInputInfo(ref LastInput value);
        [StructLayout(LayoutKind.Sequential)]
        struct LastInput { public uint Size, Time; }
        public static uint LastAction()
        {
            var last=new LastInput {Size=8};
            return GetLastInputInfo(ref last) ? last.Time : 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct GuiInfo
        {
            public int Size, Flags;
            public IntPtr Active, Focus, Capture, Menu, Move, Caret;
            public int Left, Top, Right, Bottom;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct KeyInput
        {
            public uint type;
            public Payload data;
            public KeyInput(ushort key, bool up)
            {
                type = 1;
                data = new Payload();
                data.keys.key = key;
                data.keys.flags = up ? 2u : 0u;
                data.keys.tag = new UIntPtr(Marker);
            }
        }
        [StructLayout(LayoutKind.Explicit)]
        struct Payload
        {
            [FieldOffset(0)] public KeyboardData keys;
            [FieldOffset(0)] public MouseData mouse;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct KeyboardData { public ushort key, scan; public uint flags, time; public UIntPtr tag; }
        [StructLayout(LayoutKind.Sequential)]
        struct MouseData { public int x,y; public uint data, flags, time; public UIntPtr tag; }

        public const int Marker = 0x53505458;
        public static bool Down(int key) { return GetAsyncKeyState(key) < 0; }
        public static bool OtherModifiers() { return Down(0x10) || Down(0x12) || Down(0x5b) || Down(0x5c); }
        public static IntPtr Focus(uint thread)
        {
            GuiInfo gi = new GuiInfo();
            gi.Size = Marshal.SizeOf(typeof(GuiInfo));
            return GetGUIThreadInfo(thread, ref gi) ? gi.Focus : IntPtr.Zero;
        }

        public static bool SkipEdit(IntPtr focus)
        {
            if (focus == IntPtr.Zero) return false;
            StringBuilder name = new StringBuilder(128);
            GetClassName(focus, name, name.Capacity);
            string cls = name.ToString();
            return cls.IndexOf("search", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (cls.IndexOf("edit", StringComparison.OrdinalIgnoreCase) >= 0 && (GetWindowLong(focus,-16) & 0x20) != 0);
        }

        public static string Image(uint pid)
        {
            IntPtr process = OpenProcess(0x1000, false, pid);
            if (process == IntPtr.Zero) return null;
            try
            {
                int size = 2048;
                StringBuilder name = new StringBuilder(size);
                return QueryFullProcessImageName(process,0,name,ref size) ? name.ToString() : null;
            }
            finally { CloseHandle(process); }
        }

        public static bool Paste()
        {
            if (OtherModifiers()) return false;
            bool held = Down(0x11);
            KeyInput press = new KeyInput(0x56, false), release = new KeyInput(0x56,true);
            KeyInput[] keys = held ? new [] {press, release} :
                new [] {new KeyInput(0x11,false), press, release, new KeyInput(0x11,true)};
            return SendInput((uint)keys.Length, keys, Marshal.SizeOf(typeof(KeyInput))) == keys.Length;
        }
    }

    internal sealed class PasteRequest
    {
        public IntPtr Window, Focus;
        public uint Pid, Thread, Sequence;
        public string Exe;
        public ClipboardLease Previous;
        readonly long started = Stopwatch.GetTimestamp();

        readonly uint initial=Input.LastAction();
        public volatile bool Interaction, Tracking;
        public bool UserMoved()
        {
            if (Interaction) return true;
            if (Tracking) return false;
            uint last=Input.LastAction();
            return last!=0 && initial!=0 && unchecked(last-initial)>350;
        }
        public bool SameTarget(bool allowLong=false)
        {
            if (Input.GetForegroundWindow() != Window || (!allowLong && Stopwatch.GetTimestamp() - started > 2*Stopwatch.Frequency))
                return false;
            uint current;
            return Input.GetWindowThreadProcessId(Window, out current) == Thread && current == Pid &&
                (Focus == IntPtr.Zero || Input.Focus(Thread) == Focus);
        }
    }

    // Two independent message loops. Clipboard providers and file I/O can stall;
    // neither should block a low-level keyboard hook or the settings window.
    internal sealed class Keyboard : IDisposable
    {
        readonly Action<string> notify;
        readonly Attachments files;
        readonly Input.Callback callback;
        readonly Input.Callback mouse;
        IntPtr mouseHook;
        volatile PasteRequest outstanding;
        readonly Thread inputThread, pasteThread;
        Dispatcher inputLoop, pasteLoop;
        DispatcherTimer restoreTimer;
        Forms.NativeWindow owner;
        IntPtr hook;
        volatile bool closing;
        volatile Rules rules;
        volatile ClipboardLease active;
        ClipboardLease remoteDrop;
        string dropPath;
        Transfer prepared;
        uint preparedSequence, preparedPid;
        DispatcherTimer readyTimeout;
        volatile bool receiving, cancel;
        public Action<long,long> Progress { get; set; }
        public Action<string> Report { get; set; }
        public bool IsReceiving { get { return receiving; } }
        public void Cancel() { cancel=true; }
        int attempts;
        volatile bool swallowed;

        public Keyboard(Rules initial, Attachments attachments, Action<string> onError)
        {
            rules = initial;
            files = attachments;
            notify = onError;
            callback = OnKey;
            mouse = OnMouse;
            pasteThread = Start(delegate {
                pasteLoop = Dispatcher.CurrentDispatcher;
                Forms.Application.OleRequired();
                owner = new Forms.NativeWindow();
                owner.CreateHandle(new Forms.CreateParams { Parent = new IntPtr(-3) });
                restoreTimer = new DispatcherTimer();
                restoreTimer.Tick += delegate { Restore(); };
                readyTimeout = new DispatcherTimer { Interval=TimeSpan.FromSeconds(2) };
                readyTimeout.Tick += delegate {
                    if (prepared!=null && (!rules.Enabled || !rules.Remote || preparedSequence!=ClipboardLease.Version ||
                        DateTime.UtcNow>expires || cancel)) DiscardPrepared();
                };
                files.Removed=Removed;
            }, delegate {
                restoreTimer.Stop();
                files.Removed=null;
                DiscardPrepared();
                for (int i=0; i<10 && active != null; ++i) Restore();
                owner.DestroyHandle();
            });
            try
            {
                inputThread = Start(delegate {
                    inputLoop = Dispatcher.CurrentDispatcher;
                    hook = Input.SetWindowsHookEx(13, callback, Input.GetModuleHandle(null), 0);
                    if (hook == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
                },delegate { EndWatch(); Input.UnhookWindowsHookEx(hook); });
            }
            catch { Dispose(); throw; }
        }

        static Thread Start(Action setup, Action finish)
        {
            Exception error = null;
            using (ManualResetEvent started = new ManualResetEvent(false))
            {
                Thread thread = new Thread(new ThreadStart(delegate {
                    try { setup(); }
                    catch (Exception e) { error=e; }
                    finally { started.Set(); }
                    if (error != null) return;
                    try { Dispatcher.Run(); }
                    finally { finish(); }
                }));
                thread.SetApartmentState(ApartmentState.STA);
                thread.IsBackground = true;
                thread.Start();
                started.WaitOne();
                if (error != null) throw error;
                return thread;
            }
        }

        public void Update(Rules value)
        {
            rules = value;
            if (!value.Enabled || !value.Remote) cancel=true;
        }

        // Watch clicks only until this transfer is ready. Pointer motion alone
        // does not change conversations. No text or mouse positions are stored.
        IntPtr OnMouse(int code,IntPtr message,IntPtr data)
        {
            var p=outstanding;
            if(code>=0 && p!=null)
            {
                int m=message.ToInt32();
                if(m==0x201 || m==0x204 || m==0x207 || m==0x20B || m==0x20A) p.Interaction=true;
            }
            return Input.CallNextHookEx(mouseHook,code,message,data);
        }

        void EndWatch()
        {
            outstanding=null;
            if(mouseHook!=IntPtr.Zero) { Input.UnhookWindowsHookEx(mouseHook); mouseHook=IntPtr.Zero; }
        }

        DateTime expires;
        void DiscardPrepared()
        {
            readyTimeout.Stop();
            if(prepared!=null) prepared.Dispose();
            prepared=null;
        }

        void Removed(string[] paths)
        {
            if(closing || paths.Length==0) return;
            pasteLoop.BeginInvoke(new Action(delegate {
                // Unlike text, the source of a virtual file is a live COM
                // provider which may disappear on clipboard hand-off. Clear
                // only our own stale list. A subsequent copy always wins.
                if (remoteDrop!=null && dropPath==paths[0])
                {
                    for (int i=0;i<4 && remoteDrop.Current && !remoteDrop.Restore();i++) Thread.Sleep(15);
                    remoteDrop=null; dropPath=null;
                }
            }));
        }

        IntPtr OnKey(int code, IntPtr msg, IntPtr key)
        {
            try
            {
                var request=outstanding;
                if (request!=null && code>=0 && (msg.ToInt32()==0x100 || msg.ToInt32()==0x104)
                    && Marshal.ReadIntPtr(key,16).ToInt64()!=Input.Marker && Marshal.ReadInt32(key)!=0x56)
                    request.Interaction=true;
                // Our own replays must never trigger a second conversion.
                if (code >= 0 && !closing && Marshal.ReadInt32(key) == 0x56 && Marshal.ReadIntPtr(key,16).ToInt64() != Input.Marker)
                {
                    if (msg.ToInt32() == 0x101 || msg.ToInt32() == 0x105)
                    {
                        if (swallowed) { swallowed=false; return new IntPtr(1); }
                    }
                    else if (msg.ToInt32() == 0x100)
                    {
                        if (swallowed) return new IntPtr(1);
                        if (Input.Down(0x11) && !Input.OtherModifiers() && Queue())
                        {
                            swallowed=true;
                            return new IntPtr(1);
                        }
                    }
                }
            }
            catch (Exception) { /* Leave the original shortcut untouched on lookup failure. */ }
            return Input.CallNextHookEx(hook, code, msg, key);
        }

        bool Queue()
        {
            Rules current = rules;
            ClipboardLease pending = active;
            if (!current.Enabled && pending==null) return false;
            PasteRequest p = new PasteRequest();
            p.Window = Input.GetForegroundWindow();
            if (p.Window == IntPtr.Zero) return false;
            p.Thread = Input.GetWindowThreadProcessId(p.Window, out p.Pid);
            p.Exe = Path.GetFileName(Input.Image(p.Pid));
            p.Focus = Input.Focus(p.Thread);
            if (Input.SkipEdit(p.Focus)) p.Exe = null;
            if (pending==null && (!current.Applies(p.Exe) ||
                (!(current.Text && ClipboardLease.IsText()) && !(current.Remote && RemoteClipboard.Offered())))) return false;
            if (receiving) return true;
            p.Sequence = ClipboardLease.Version;
            p.Previous = pending;
            pasteLoop.BeginInvoke(new Action(delegate { Handle(p); }));
            return true;
        }

        void Receive(PasteRequest request,uint sequence)
        {
            Transfer batch=null;
            bool published=false, delivered=false;
            cancel=false;
            receiving=true;
            IntPtr sourceOwner=ClipboardLease.Owner;
            bool vmware=RemoteClipboard.IsVMware(RemoteClipboard.Provider(sourceOwner));
            string origin=vmware ? "VMware" : "远程文件";
            string mode=ClipboardLease.HasPaths ? "文件路径" : "文件流";
            Action<string> status=delegate(string result) {
                if(Report!=null) Report(origin+" · "+mode+" · "+result);
            };
            var clock=Stopwatch.StartNew();
            try
            {
                status("读取中");
                if (prepared!=null && preparedSequence==sequence && preparedPid==request.Pid && DateTime.UtcNow<=expires)
                {
                    batch=prepared;
                    prepared=null;
                    readyTimeout.Stop();
                }
                else
                {
                    DiscardPrepared();
                    inputLoop.Invoke(new Action(delegate {
                        if(closing) return;
                        outstanding=request;
                        mouseHook=Input.SetWindowsHookEx(14,mouse,Input.GetModuleHandle(null),0);
                        request.Tracking=mouseHook!=IntPtr.Zero;
                    }));
                    batch=files.Begin(request.Pid,request.Exe);
                    if(Progress!=null) Progress(0,0);
                    long last=0;
                    Action<long,long> progress=delegate(long current,long total) {
                        if(Progress!=null && (clock.ElapsedMilliseconds-last>150 || current==total))
                        { Progress(current,total); last=clock.ElapsedMilliseconds; }
                    };
                    Func<bool> stopped=delegate { return cancel || closing || !rules.Remote || !rules.Applies(request.Exe); };
                    if(vmware)
                        sequence=RemoteClipboard.ExtractVMware(owner.Handle,sourceOwner,sequence,batch,progress,stopped);
                    else
                    {
                        sequence=ClipboardLease.RenderOffer(owner.Handle,sourceOwner,sequence);
                        RemoteClipboard.Extract(batch,progress,delegate { return stopped()
                            || ClipboardLease.Owner!=sourceOwner || ClipboardLease.Version!=sequence; });
                    }
                }
                if(cancel || closing || !rules.Remote || !rules.Applies(request.Exe)) return;
                if (ClipboardLease.Owner!=sourceOwner || ClipboardLease.Version!=sequence)
                    throw new OperationCanceledException();
                batch.Prepare();
                if(cancel || closing || !rules.Remote || !rules.Applies(request.Exe)) return;
                if(vmware)
                {
                    // Wait for a transient transfer window to release focus.
                    // Do not activate any window or override user interaction.
                    for (int i=0;i<50 && !request.UserMoved() && !request.SameTarget(true);i++)
                    {
                        if (closing || cancel || ClipboardLease.Version!=sequence) throw new OperationCanceledException();
                        Thread.Sleep(25);
                    }
                    for(int i=0;i<30 && swallowed && !request.UserMoved();i++) Thread.Sleep(10);
                }
                if (!request.SameTarget(true) || request.UserMoved())
                {
                    prepared=batch;
                    batch=null;
                    preparedSequence=sequence;
                    preparedPid=request.Pid;
                    expires=DateTime.UtcNow.AddMinutes(2);
                    readyTimeout.Start();
                    status("已就绪，请再按 Ctrl+V");
                    notify("文件已就绪。请在目标聊天框中再按一次 Ctrl+V。");
                    return;
                }
                var lease=ClipboardLease.ForTransfer(owner.Handle,sequence);
                string[] paths=batch.Paths;
                if(cancel || closing) return;
                if (!lease.Publish(paths)) throw new InvalidOperationException("剪贴板已变化或正被占用，请重新粘贴。");
                remoteDrop=lease;
                dropPath=paths[0];
                published=true;
                if (vmware) Thread.Sleep(60);
                if (closing || cancel || !rules.Applies(request.Exe) || !lease.Current || !request.SameTarget(true) || request.UserMoved() || !Input.Paste())
                    throw new InvalidOperationException("窗口已切换或无法粘贴，请重新复制。");
                batch.Delivered();
                delivered=true;
                status("已请求粘贴 "+paths.Length+" 个文件");
            }
            catch(OperationCanceledException)
            {
                status(cancel?"已取消":"剪贴板或设置已变化");
                if (!closing) notify(cancel?"已取消文件中转。":"剪贴板或设置已变化，已停止中转。");
            }
            catch(InvalidOperationException e) { status("失败 "+e.GetBaseException().HResult.ToString("X8")); notify(e.Message); }
            catch(Exception e) { status("失败 "+e.HResult.ToString("X8")); notify("未能读取远程文件，请检查连接、剪贴板共享和剩余空间。"); }
            finally
            {
                if(!closing && outstanding!=null) inputLoop.BeginInvoke(DispatcherPriority.Send,new Action(EndWatch));
                if (published && !delivered && remoteDrop!=null) remoteDrop.Restore();
                if (batch!=null) batch.Dispose();
                receiving=false;
                if(Progress!=null) Progress(-1,0);
            }
        }

        void Handle(PasteRequest request)
        {
            if (closing || receiving || !request.SameTarget()) return;
            if (active != null && !Restore()) return;
            uint sequence = ClipboardLease.Version;
            if (sequence != request.Sequence && (request.Previous==null ||
                !request.Previous.WasRestored(request.Sequence,sequence))) return;
            bool sent = false;
            Transfer batch=null;
            try
            {
                Rules current = rules;
                if (current.Applies(request.Exe))
                {
                    if (current.Remote && RemoteClipboard.Offered())
                    {
                        Receive(request,sequence);
                        return;
                    }
                    ClipboardLease pending = ClipboardLease.Capture(owner.Handle, current, sequence);
                    if (pending != null && request.SameTarget())
                    {
                        batch=files.Begin(request.Pid,request.Exe);
                        batch.WriteText(pending.Text);
                        batch.Prepare();
                        if (!closing && request.SameTarget() && pending.Publish(batch.Paths))
                        {
                            active = pending;
                            attempts = 0;
                            restoreTimer.Interval = TimeSpan.FromMilliseconds(550);
                            restoreTimer.Start();
                        }
                        else
                        {
                            if (!closing && request.SameTarget() && ClipboardLease.Version == sequence)
                                notify("未能放入附件，剪贴板可能正被占用。请重试。");
                            return;
                        }
                    }
                }
                if (closing || !request.SameTarget() || (active != null && !active.Current)) return;
                sent = Input.Paste();
                if (sent && batch!=null) batch.Delivered();
                if (!sent) notify("未能粘贴，请检查目标窗口权限和快捷键。");
            }
            catch (InvalidOperationException e) { notify(e.Message); }
            catch (Exception)
            {
                notify("未能生成 TXT 文件。请检查本地存储或稍后重试。");
            }
            finally
            {
                if (!sent && active != null) Restore();
                if (batch!=null) batch.Dispose();
            }
        }

        bool Restore()
        {
            restoreTimer.Stop();
            if (active != null && !active.Restore())
            {
                if (++attempts < 24)
                {
                    restoreTimer.Interval = TimeSpan.FromMilliseconds(100);
                    restoreTimer.Start();
                    return false;
                }
                notify("剪贴板正被占用，未能恢复全部内容。");
            }
            active = null;
            return true;
        }

        public void Dispose()
        {
            closing = true;
            if (inputThread != null) { inputLoop.BeginInvokeShutdown(DispatcherPriority.Send); inputThread.Join(1000); }
            if (pasteThread != null) { pasteLoop.BeginInvokeShutdown(DispatcherPriority.Send); pasteThread.Join(2200); }
        }
    }
}
