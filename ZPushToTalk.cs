// Z Push to Talk - for the SCUF Nemesis Pro.
// Reads the physical state of the Z button from the controller's own config channel (the same
// live button report SCUF's companion app uses on its test screen). While Z is held it either
//   - holds down one keyboard key, or
//   - unmutes one microphone in Windows (muted the rest of the time; no input is sent to any program).
// Nothing is written to the controller's profiles.
//
// Build: build.ps1 (uses the C# compiler that ships with Windows, so C# 5 syntax only).
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32.SafeHandles;

// ---------------------------------------------------------------- controller protocol
static class Proto
{
    public const int ZPhysicalBit = 18;

    static ushort Crc(List<byte> data)
    {
        int crc = 0xFFFF;
        foreach (byte b in data)
        {
            crc ^= b << 8;
            for (int i = 0; i < 8; i++)
                crc = (crc & 0x8000) != 0 ? ((crc << 1) ^ 0x1021) & 0xFFFF : (crc << 1) & 0xFFFF;
        }
        return (ushort)crc;
    }

    // frame = 2 header bytes + COBS(data + crc16) + 0
    public static byte[] Build(int source, int dest, int pipe, int session, byte[] data)
    {
        byte h0 = (byte)((source & 7) << 2 | (dest & 7) << 5);
        byte h1 = (byte)((pipe & 15) | (session & 15) << 4);
        var sum = new List<byte> { h0, h1 };
        sum.AddRange(data);
        ushort crc = Crc(sum);
        var body = new List<byte>(data);
        body.Add((byte)crc);
        body.Add((byte)(crc >> 8));

        var o = new List<byte> { h0, h1, 0 };
        int codeAt = 2, dist = 1;
        foreach (byte b in body)   // every message here is far below the 254-byte COBS block limit
        {
            if (b == 0) { o[codeAt] = (byte)dist; codeAt = o.Count; o.Add(0); dist = 1; }
            else { o.Add(b); dist++; }
        }
        o[codeAt] = (byte)dist;
        o.Add(0);
        return o.ToArray();
    }

    // Returns the data part, or null when this is not one complete, valid frame.
    public static byte[] Parse(byte[] buf, int start, int end, out int pipe, out int session)
    {
        pipe = 0; session = 0;
        if (end - start < 5) return null;
        byte h0 = buf[start], h1 = buf[start + 1];
        pipe = h1 & 15; session = h1 >> 4;
        if ((h0 & 3) != 0 || pipe < 1 || pipe > 3) return null;
        var o = new List<byte>();
        int i = start + 2;
        while (true)
        {
            if (i >= end) return null;
            int code = buf[i++];
            if (code == 0) break;
            for (int j = 1; j < code; j++)
            {
                if (i >= end || buf[i] == 0) return null;
                o.Add(buf[i++]);
            }
            if (i < end && buf[i] != 0) o.Add(0);
        }
        if (o.Count < 4) return null;
        int crc = o[o.Count - 2] | o[o.Count - 1] << 8;
        o.RemoveRange(o.Count - 2, 2);
        var sum = new List<byte> { h0, h1 };
        sum.AddRange(o);
        return Crc(sum) == crc ? o.ToArray() : null;
    }
}

// ---------------------------------------------------------------- finding the HID channel
class HidPath { public string Path; public int Pid, InLen, OutLen; }

static class Hid
{
    [StructLayout(LayoutKind.Sequential)] struct IfData { public int Size; public Guid G; public int Flags; public IntPtr R; }
    [StructLayout(LayoutKind.Sequential)] struct Attr { public int Size; public ushort Vid, Pid, Ver; }
    [StructLayout(LayoutKind.Sequential)]
    struct Caps
    {
        public ushort Usage, UsagePage, InLen, OutLen, FeatLen;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 27)] public ushort[] Rest;
    }
    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("hid.dll")] static extern bool HidD_GetAttributes(SafeFileHandle h, ref Attr a);
    [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr p);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr p);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr p, out Caps c);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern IntPtr SetupDiGetClassDevs(ref Guid g, IntPtr e, IntPtr w, int f);
    [DllImport("setupapi.dll")] static extern bool SetupDiEnumDeviceInterfaces(IntPtr s, IntPtr d, ref Guid g, int i, ref IfData o);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode)] static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr s, ref IfData d, IntPtr o, int size, out int need, IntPtr info);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr s);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string n, uint access, int share, IntPtr sa, int disp, int flags, IntPtr t);

    public static SafeFileHandle Open(string path, bool io)
    {
        return CreateFile(path, io ? 0xC0000000u : 0u, 3, IntPtr.Zero, 3, io ? 0x40000000 : 0, IntPtr.Zero);
    }

    public static Action<string> Trace = delegate { };

    public static HidPath Find()
    {
        Guid g; HidD_GetHidGuid(out g);
        IntPtr set = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, 0x12);
        HidPath best = null;
        try
        {
            for (int i = 0; ; i++)
            {
                var d = new IfData(); d.Size = Marshal.SizeOf(typeof(IfData));
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref d)) break;
                int need;
                SetupDiGetDeviceInterfaceDetail(set, ref d, IntPtr.Zero, 0, out need, IntPtr.Zero);
                if (need <= 0) continue;
                IntPtr mem = Marshal.AllocHGlobal(need);
                string path = null;
                try
                {
                    Marshal.WriteInt32(mem, 8);
                    if (SetupDiGetDeviceInterfaceDetail(set, ref d, mem, need, out need, IntPtr.Zero))
                        path = Marshal.PtrToStringUni(IntPtr.Add(mem, 4));
                }
                finally { Marshal.FreeHGlobal(mem); }
                if (path == null || path.IndexOf("vid_1b1c", StringComparison.OrdinalIgnoreCase) < 0) continue;
                using (var h = Open(path, false))
                {
                    if (h.IsInvalid) continue;
                    var a = new Attr(); a.Size = Marshal.SizeOf(typeof(Attr));
                    if (!HidD_GetAttributes(h, ref a)) continue;
                    if (a.Vid != 0x1B1C || a.Pid < 0x3A3F || a.Pid > 0x3A42) continue;
                    IntPtr pp; if (!HidD_GetPreparsedData(h, out pp)) continue;
                    Caps c; HidP_GetCaps(pp, out c); HidD_FreePreparsedData(pp);
                    Trace(string.Format("channel {0} page={1:X4} usage={2} in={3} out={4}", path, c.UsagePage, c.Usage, c.InLen, c.OutLen));
                    if ((c.UsagePage != 0xFF42 && c.UsagePage != 0xFF43) || c.Usage != 1) continue;
                    var p = new HidPath { Path = path, Pid = a.Pid, InLen = c.InLen, OutLen = c.OutLen };
                    // a cabled controller (3A3F / 3A40) wins over the wireless receiver
                    if (best == null || (p.Pid <= 0x3A40 && best.Pid > 0x3A40)) best = p;
                }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return best;
    }
}

// ---------------------------------------------------------------- talking to the controller
class Controller
{
    public event Action<bool> ZChanged;
    public event Action<string, bool> Status;
    public Action<string> Log = delegate { };

    public bool LogRaw;
    volatile bool stop;
    Thread worker;
    FileStream fs;
    HidPath dev;
    int session, source;
    bool z;
    readonly object gate = new object();
    volatile bool broken;
    int wantCmd = -1; byte[] reply;
    readonly AutoResetEvent replied = new AutoResetEvent(false);
    readonly ManualResetEvent wake = new ManualResetEvent(false);

    public void Start() { worker = new Thread(Run); worker.IsBackground = true; worker.Start(); }
    public void Stop() { stop = true; wake.Set(); if (worker != null) worker.Join(4000); }

    void SetZ(bool down)
    {
        lock (gate) { if (z == down) return; z = down; }
        Log("Z " + (down ? "DOWN" : "up"));
        var h = ZChanged; if (h != null) h(down);
    }
    void Say(string s, bool ok) { Log("status: " + s); var h = Status; if (h != null) h(s, ok); }

    void Run()
    {
        string last = null;
        while (!stop)
        {
            string msg;
            try
            {
                dev = Hid.Find();
                if (dev == null) msg = "Controller not found. Plug it in or turn it on.";
                else { last = null; Session(); msg = "Controller disconnected. Reconnecting..."; }
            }
            catch (Exception e) { msg = "Can't read the controller yet (" + e.Message + "). Retrying..."; }
            SetZ(false);
            if (stop) break;
            if (msg != last) { Say(msg, false); last = msg; }
            wake.WaitOne(1500);
        }
    }

    void Session()
    {
        bool wireless = dev.Pid > 0x3A40;
        source = wireless ? 3 : 2;
        broken = false; session = 0;
        Log(string.Format("open pid={0:X4} in={1} out={2}", dev.Pid, dev.InLen, dev.OutLen));
        var h = Hid.Open(dev.Path, true);
        if (h.IsInvalid) throw new IOException("channel is busy");
        fs = new FileStream(h, FileAccess.ReadWrite, 1, true);
        try
        {
            var reader = new Thread(ReadLoop); reader.IsBackground = true; reader.Start(fs);

            var token = new byte[4]; new Random().NextBytes(token);
            byte[] r = Command(0, token);
            if (r.Length < 5 || r[1] != token[0] || r[2] != token[1] || r[3] != token[2] || r[4] != token[3])
                throw new IOException("another app is talking to it");
            session = r[0];
            Log("session " + session);
            Command(46, 1);
            Say(wireless ? "Controller connected (wireless)" : "Controller connected (USB cable)", true);

            // Every 2 s: still connected, and reporting still on? SCUF's app switches it off when
            // its test screen closes, which would otherwise leave the key stuck down.
            while (!stop && !broken)
            {
                wake.WaitOne(2000);
                if (stop || broken) break;
                byte[] on = Command(47);
                if (on.Length < 1 || on[0] != 1) { Log("reporting was off, turning on"); SetZ(false); Command(46, 1); }
            }
        }
        finally
        {
            if (session != 0 && !broken)
            {
                try { Command(46, 0); } catch { }
                try { Command(1, (byte)session); } catch { }
                Log("session closed");
            }
            broken = true;
            try { fs.Dispose(); } catch { }
        }
    }

    byte[] Command(int id, params byte[] payload)
    {
        for (int attempt = 0; ; attempt++)
        {
            var data = new byte[2 + payload.Length];
            data[0] = (byte)id; data[1] = (byte)(id >> 8);
            payload.CopyTo(data, 2);
            byte[] frame = Proto.Build(source, 4, 1, session, data);
            var report = new byte[Math.Max(dev.OutLen, frame.Length + 1)];
            report[0] = 2;
            frame.CopyTo(report, 1);
            lock (gate) { wantCmd = id; reply = null; }
            replied.Reset();
            if (LogRaw) Log("out " + BitConverter.ToString(report, 0, 24));
            fs.Write(report, 0, report.Length);
            fs.Flush();
            bool got = replied.WaitOne(source == 3 ? 3000 : 1000);
            lock (gate)
            {
                wantCmd = -1;
                if (got && reply != null)
                {
                    if (reply[2] != 0) throw new IOException("controller refused command " + id + ", status " + reply[2]);
                    var o = new byte[reply.Length - 3];
                    Array.Copy(reply, 3, o, 0, o.Length);
                    return o;
                }
            }
            if (broken) throw new IOException("disconnected");
            if (attempt >= 1) throw new IOException("no answer");
        }
    }

    void ReadLoop(object o)
    {
        var f = (FileStream)o;
        var buf = new byte[dev.InLen];
        try
        {
            while (true)
            {
                int n = f.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                if (LogRaw) Log("in  " + BitConverter.ToString(buf, 0, Math.Min(n, 24)));
                if (buf[0] != 0 && buf[0] != 1 && buf[0] != 3) continue;   // report marker: 0 by cable
                int pipe, sess;
                byte[] d = Proto.Parse(buf, 1, n, out pipe, out sess);
                if (d == null || d.Length < 2) continue;
                int id = d[0] | d[1] << 8;
                if (pipe == 3)
                {
                    if (id == 9 && d.Length >= 6)
                        SetZ((BitConverter.ToUInt32(d, 2) & (1u << Proto.ZPhysicalBit)) != 0);
                }
                else if (pipe == 2 && d.Length >= 3)
                {
                    // SCUF's app may be open too; ignore the answers meant for its session.
                    lock (gate)
                        if (id == wantCmd && (id == 0 || sess == session)) { reply = d; replied.Set(); }
                }
            }
        }
        catch { }
        if (f == fs) { broken = true; replied.Set(); SetZ(false); }
    }
}

// ---------------------------------------------------------------- keyboard key
static class Keyboard
{
    [StructLayout(LayoutKind.Sequential)] struct KI { public ushort Vk, Scan; public uint Flags, Time; public IntPtr Extra; public long Pad; }
    [StructLayout(LayoutKind.Sequential)] struct Input { public int Type; public KI K; }
    [DllImport("user32.dll", SetLastError = true)] static extern uint SendInput(uint n, Input[] i, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetKeyNameText(int l, StringBuilder s, int n);

    public static bool Send(int scan, bool ext, bool down)
    {
        var i = new Input[1];
        i[0].Type = 1;
        i[0].K.Scan = (ushort)scan;
        i[0].K.Flags = 8u | (ext ? 1u : 0u) | (down ? 0u : 2u);
        return SendInput(1, i, Marshal.SizeOf(typeof(Input))) == 1;
    }
    public static int InputSize { get { return Marshal.SizeOf(typeof(Input)); } }
    public static string Name(int scan, bool ext)
    {
        var s = new StringBuilder(64);
        GetKeyNameText(scan << 16 | (ext ? 1 << 24 : 0), s, 64);
        return s.Length > 0 ? s.ToString() : "key " + scan;
    }
}

// ---------------------------------------------------------------- microphone mute
[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMEnum { }
[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMEnum
{
    void EnumAudioEndpoints(int flow, int mask, out IMMCol c);
    void GetDefaultAudioEndpoint(int flow, int role, out IMMDev d);
    void GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDev d);
}
[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMCol { void GetCount(out int n); void Item(int i, out IMMDev d); }
[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDev
{
    void Activate(ref Guid iid, int ctx, IntPtr p, [MarshalAs(UnmanagedType.IUnknown)] out object o);
    void OpenPropertyStore(int access, out IProps p);
    void GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
}
[StructLayout(LayoutKind.Sequential)] struct PropKey { public Guid G; public int Pid; }
[StructLayout(LayoutKind.Sequential)] struct PropVar { public short Vt, A, B, C; public IntPtr P, Q; }
[ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IProps { void GetCount(out int n); void GetAt(int i, out PropKey k); void GetValue(ref PropKey k, out PropVar v); }
[ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IVol
{
    void a(); void b(); void c(); void d(); void e(); void f(); void g(); void h(); void i(); void j(); void k();
    void SetMute([MarshalAs(UnmanagedType.Bool)] bool m, ref Guid ctx);
    void GetMute([MarshalAs(UnmanagedType.Bool)] out bool m);
}

class Mic { public string Id, Name; public override string ToString() { return Name; } }

static class Mics
{
    [DllImport("ole32.dll")] static extern int PropVariantClear(ref PropVar v);

    public static List<Mic> All(out string defaultId)
    {
        var e = (IMMEnum)new MMEnum();
        var list = new List<Mic>();
        IMMCol c; e.EnumAudioEndpoints(1, 1, out c);
        int n; c.GetCount(out n);
        for (int i = 0; i < n; i++)
        {
            IMMDev d; c.Item(i, out d);
            var m = new Mic(); d.GetId(out m.Id);
            IProps p; d.OpenPropertyStore(0, out p);
            var k = new PropKey { G = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), Pid = 14 };
            PropVar v; p.GetValue(ref k, out v);
            m.Name = v.Vt == 31 ? Marshal.PtrToStringUni(v.P) : m.Id;
            PropVariantClear(ref v);
            list.Add(m);
        }
        defaultId = null;
        try { IMMDev d; e.GetDefaultAudioEndpoint(1, 2, out d); d.GetId(out defaultId); } catch { }
        return list;
    }
    static IVol Vol(string id)
    {
        IMMDev d; ((IMMEnum)new MMEnum()).GetDevice(id, out d);
        var iid = typeof(IVol).GUID; object o;
        d.Activate(ref iid, 23, IntPtr.Zero, out o);
        return (IVol)o;
    }
    public static bool Get(string id) { bool m; Vol(id).GetMute(out m); return m; }
    public static void Set(string id, bool mute) { var g = Guid.Empty; Vol(id).SetMute(mute, ref g); }
}

// ---------------------------------------------------------------- window
// A radio button whose dot uses the app color instead of the Windows accent color.
class Radio : RadioButton
{
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        float d = Height * 0.54f, y = (Height - d) / 2f;
        using (var fill = new SolidBrush(Checked ? MainForm.Cyan : Color.White)) g.FillEllipse(fill, 1, y, d, d);
        using (var edge = new Pen(Checked ? Color.Black : Color.Gray, Height / 22f)) g.DrawEllipse(edge, 1, y, d, d);
        if (Checked) g.FillEllipse(Brushes.Black, 1 + d * 0.3f, y + d * 0.3f, d * 0.4f, d * 0.4f);
        int x = (int)(d + Height * 0.2f);
        var r = new Rectangle(x, 0, Width - x, Height);
        TextRenderer.DrawText(g, Text, Font, r, ForeColor, TextFormatFlags.Left | TextFormatFlags.VerticalCenter);
        if (Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(g, ClientRectangle);
    }
}

class MainForm : Form
{
    public static readonly Color Cyan = Color.FromArgb(0, 255, 255);   // #00FFFF, the app color
    public static readonly Color Teal = Color.FromArgb(0, 110, 115);   // dark version, for text
    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
    enum Mode { Off, Key, Mic }
    readonly string file = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "settings.txt");
    readonly Controller pad = new Controller();
    readonly Label status = new Label(), zLight = new Label();
    readonly RadioButton rOff = new Radio(), rMic = new Radio(), rKey = new Radio();
    readonly ComboBox micBox = new ComboBox();
    readonly Button keyBtn = new Button();

    Mode mode = Mode.Off;
    int scan = 0x2F; bool ext;          // V
    string micId;
    bool zDown, capturing, connected, loading = true;
    bool keyHeld; int heldScan; bool heldExt;
    string mutedId;                     // microphone this app is currently controlling
    readonly NotifyIcon tray = new NotifyIcon();
    readonly Icon iconUp = Badge(Cyan, Color.Black), iconDown = Badge(Color.Black, Cyan);
    bool exiting, tipped;
    RegisteredWaitHandle showWait;

    static Icon Badge(Color c, Color z)
    {
        using (var b = new Bitmap(32, 32))
        {
            using (var g = Graphics.FromImage(b))
            using (var f = new Font("Segoe UI", 20f, FontStyle.Bold, GraphicsUnit.Pixel))
            using (var br = new SolidBrush(c))
            using (var ink = new SolidBrush(z))
            using (var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center })
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
                g.FillEllipse(br, 1, 1, 29, 29);
                using (var edge = new Pen(Color.Black, 2f)) g.DrawEllipse(edge, 1, 1, 29, 29);
                g.DrawString("Z", f, ink, new RectangleF(0, 0, 32, 32), sf);
            }
            return Icon.FromHandle(b.GetHicon());   // two icons, kept for the life of the app
        }
    }

    public MainForm()
    {
        Text = "Z Push to Talk for SCUF Nemesis Pro";
        Font = new Font("Segoe UI", 10f);
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoScaleDimensions = new SizeF(96, 96);
        ClientSize = new Size(470, 438);
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.White;

        Put(status, 20, 14, 430, 24); status.Text = "Looking for the controller...";
        Put(zLight, 20, 44, 430, 50);
        zLight.TextAlign = ContentAlignment.MiddleCenter;
        zLight.Paint += (o, e) => { if (zDown) e.Graphics.DrawRectangle(Pens.Black, 0, 0, zLight.Width - 1, zLight.Height - 1); };
        var top = new Label(); Put(top, 0, 0, 470, 1); top.BackColor = Color.Black;   // line under the title bar
        zLight.Font = new Font("Segoe UI Semibold", 12f);

        var bold = new Font("Segoe UI Semibold", 10.5f);
        Text_("Choose what the Z button does:", 20, 112, 430, bold, Color.Black);

        Put(rMic, 20, 144, 430, 26); rMic.Text = "Turn my microphone on while I hold Z"; rMic.Font = bold;
        Text_("The rest of the time, your mic is off in every app.", 38, 170, 412, Font, Grey);
        Text_("Microphone:", 38, 199, 92, Font, Color.Black);
        Put(micBox, 132, 196, 318, 28); micBox.DropDownStyle = ComboBoxStyle.DropDownList; micBox.DropDownWidth = 380;

        Put(rKey, 20, 240, 430, 26); rKey.Text = "Press a keyboard key while I hold Z"; rKey.Font = bold;
        Text_("Use the same key as push-to-talk in your voice chat app.", 38, 266, 412, Font, Grey);
        Text_("Key:", 38, 297, 92, Font, Color.Black);
        Put(keyBtn, 132, 292, 318, 32);

        Put(rOff, 20, 340, 430, 26); rOff.Text = "Nothing (turned off)"; rOff.Font = bold;

        var line = new Label(); Put(line, 0, 378, 470, 1); line.BackColor = Color.FromArgb(215, 215, 215);
        var hide = new Button(); Put(hide, 20, 391, 270, 34); hide.Text = "Run in the background";
        hide.Click += delegate { HideMe(); };
        var quit = new Button(); Put(quit, 302, 391, 148, 34); quit.Text = "Quit";
        quit.Click += delegate { exiting = true; Close(); };
        Flat(keyBtn); Flat(hide); Flat(quit);

        Icon = iconUp;
        var menu = new ContextMenuStrip();
        menu.Items.Add("Open", null, delegate { ShowMe(); });
        menu.Items.Add("Quit", null, delegate { exiting = true; Close(); });
        tray.ContextMenuStrip = menu;
        tray.MouseClick += (s, e) => { if (e.Button == MouseButtons.Left) ShowMe(); };

        Load_();
        EventHandler pick = delegate { if (!loading) Apply(); };
        rOff.CheckedChanged += pick; rMic.CheckedChanged += pick; rKey.CheckedChanged += pick;
        micBox.SelectedIndexChanged += pick;
        keyBtn.Click += delegate { Release(); capturing = true; Draw(); };
        keyBtn.LostFocus += delegate { if (capturing) { capturing = false; Draw(); } };

        pad.Status += (s, ok) => Ui(delegate { connected = ok; status.Text = s; status.ForeColor = ok ? Teal : Color.FromArgb(160, 60, 0); Draw(); });
        pad.ZChanged += d => Ui(delegate { zDown = d; Act(); Draw(); });
        Microsoft.Win32.SystemEvents.SessionEnding += delegate { Release(); FreeMic(); };
    }

    static void Flat(Button b)
    {
        b.FlatStyle = FlatStyle.Flat; b.BackColor = Cyan; b.ForeColor = Color.Black;
        b.FlatAppearance.BorderColor = Color.Black;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(150, 255, 255);
        b.FlatAppearance.MouseDownBackColor = Color.FromArgb(0, 215, 215);
    }
    // Colors the title bar on Windows 11. Windows 10 ignores it.
    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        int back = ColorTranslator.ToWin32(Cyan), text = 0;
        DwmSetWindowAttribute(Handle, 35, ref back, 4);
        DwmSetWindowAttribute(Handle, 36, ref text, 4);
        DwmSetWindowAttribute(Handle, 34, ref text, 4);   // black window border
    }
    static readonly Color Grey = Color.FromArgb(95, 95, 95);
    void Put(Control c, int x, int y, int w, int h) { c.SetBounds(x, y, w, h); Controls.Add(c); }
    void Text_(string t, int x, int y, int w, Font f, Color c) { var l = new Label { Text = t, Font = f, ForeColor = c }; Put(l, x, y, w, 24); }
    void Ui(Action a) { try { if (IsHandleCreated && !IsDisposed) BeginInvoke(a); } catch (InvalidOperationException) { } }

    // Opening the app again while it runs in the background brings this window back.
    public void ListenForShow(EventWaitHandle show)
    {
        showWait = ThreadPool.RegisterWaitForSingleObject(show, delegate { Ui(ShowMe); }, null, -1, false);
    }
    void ShowMe() { Show(); WindowState = FormWindowState.Normal; Activate(); }

    protected override void OnShown(EventArgs e) { base.OnShown(e); loading = false; Apply(); tray.Visible = true; pad.Start(); }

    // The X only hides the window. Quit (button or tray menu), or Windows shutting down, really closes it.
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            HideMe();
        }
        base.OnFormClosing(e);
    }
    void HideMe()
    {
        Hide();
        if (tipped) return;
        tipped = true; Save();
        tray.ShowBalloonTip(6000, "Still running", "Z Push to Talk is by the clock. Right-click its icon and choose Quit to stop it.", ToolTipIcon.Info);
    }
    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        tray.Visible = false;
        if (showWait != null) showWait.Unregister(null);
        Release(); FreeMic(); pad.Stop(); base.OnFormClosed(e);
    }

    // Catches every key, including Tab, arrows and Alt combinations, while choosing one.
    protected override bool ProcessCmdKey(ref Message m, Keys k)
    {
        if (!capturing) return base.ProcessCmdKey(ref m, k);
        capturing = false;
        if ((k & Keys.KeyCode) != Keys.Escape)
        {
            long l = m.LParam.ToInt64();
            int s = (int)(l >> 16 & 0xFF);
            if (s != 0) { scan = s; ext = (l >> 24 & 1) != 0; rKey.Checked = true; }
        }
        Apply();
        return true;
    }

    void Apply()
    {
        Release(); FreeMic();
        mode = rMic.Checked ? Mode.Mic : rKey.Checked ? Mode.Key : Mode.Off;
        var m = micBox.SelectedItem as Mic;
        if (m != null) micId = m.Id;
        if (mode == Mode.Mic && micId != null)
        {
            try
            {
                mutedId = micId;
                Save();                 // recorded first, so a crash can't leave the mic muted for good
                Mics.Set(micId, true);
            }
            catch (Exception) { mutedId = null; }
        }
        Save(); Act(); Draw();
    }

    void Act()
    {
        if (mode == Mode.Key && !capturing)
        {
            if (zDown && !keyHeld) { heldScan = scan; heldExt = ext; keyHeld = Keyboard.Send(scan, ext, true); }
            else if (!zDown) Release();
        }
        else if (mode == Mode.Mic && mutedId != null)
        {
            try { Mics.Set(mutedId, !zDown); } catch (Exception) { }
        }
    }
    void Release() { if (keyHeld) { keyHeld = false; Keyboard.Send(heldScan, heldExt, false); } }
    void FreeMic()
    {
        if (mutedId == null) return;
        try { Mics.Set(mutedId, false); mutedId = null; Save(); } catch (Exception) { }
    }

    void Draw()
    {
        string key = Keyboard.Name(scan, ext);
        keyBtn.Text = capturing ? "Press any key now (Esc to cancel)" : key + "   (click to change)";
        keyBtn.Enabled = mode == Mode.Key;
        keyBtn.BackColor = keyBtn.Enabled ? Cyan : Color.FromArgb(245, 245, 245);
        keyBtn.FlatAppearance.BorderColor = keyBtn.Enabled ? Color.Black : Color.FromArgb(205, 205, 205);
        micBox.Enabled = mode == Mode.Mic;
        string up, down;
        if (mode == Mode.Mic && mutedId == null) up = down = "Mic not found  -  it is NOT muted";
        else if (mode == Mode.Mic)
        {
            up = connected ? "Mic OFF  -  hold Z on the controller to talk" : "Mic OFF  -  controller not connected";
            down = "Mic ON  -  you can talk";
        }
        else
        {
            up = !connected ? "Connect the controller to start" :
                mode == Mode.Key ? "Hold Z on the controller to press \"" + key + "\"" : "Hold Z on the controller to test it";
            down = mode == Mode.Key ? "Pressing \"" + key + "\" on the keyboard" : "Z works!  Now choose an option below";
        }
        zLight.Text = zDown ? down : up;
        tray.Icon = zDown ? iconDown : iconUp;
        tray.Text = "Z Push to Talk - " + (mode == Mode.Off ? "off" : mode == Mode.Key ? "holds " + (key.Length > 20 ? "a key" : key) : mutedId == null ? "mic not found" : "mic muted until Z");
        zLight.BackColor = zDown ? Cyan : Color.FromArgb(235, 235, 235);
    }

    void Load_()
    {
        string stuck = null;
        try
        {
            foreach (string line in File.ReadAllLines(file))
            {
                int i = line.IndexOf('='); if (i < 0) continue;
                string k = line.Substring(0, i), v = line.Substring(i + 1);
                if (k == "mode") Enum.TryParse(v, out mode);
                else if (k == "scan") int.TryParse(v, out scan);
                else if (k == "ext") ext = v == "1";
                else if (k == "tipped") tipped = v == "1";
                else if (k == "mic" && v != "") micId = v;
                else if (k == "muted" && v != "") stuck = v;
            }
        }
        catch (IOException) { }
        if (stuck != null) { mutedId = stuck; FreeMic(); }   // last run ended without cleaning up
        try
        {
            string def;
            foreach (Mic m in Mics.All(out def))
            {
                int i = micBox.Items.Add(m);
                if (m.Id == micId || (micId == null && m.Id == def)) micBox.SelectedIndex = i;
            }
        }
        catch (Exception) { }
        rOff.Checked = mode == Mode.Off; rMic.Checked = mode == Mode.Mic; rKey.Checked = mode == Mode.Key;
    }
    void Save()
    {
        try
        {
            File.WriteAllLines(file, new[] { "mode=" + mode, "scan=" + scan, "ext=" + (ext ? "1" : "0"), "mic=" + micId, "muted=" + mutedId, "tipped=" + (tipped ? "1" : "0") });
        }
        catch (Exception) { }
    }
}

static class Program
{
    [DllImport("user32.dll")] static extern bool SetProcessDPIAware();

    [STAThread]
    static int Main(string[] a)
    {
        if (a.Length > 1 && a[0] == "--check") return Check(a);
        bool first;
        using (var show = new EventWaitHandle(false, EventResetMode.AutoReset, "ZPushToTalk.Show"))
        using (new Mutex(true, "ZPushToTalk.SingleInstance", out first))
        {
            if (!first) { show.Set(); return 0; }
            SetProcessDPIAware();
            Application.EnableVisualStyles();
            var form = new MainForm();
            form.ListenForShow(show);
            Application.Run(form);
        }
        return 0;
    }

    // --check <log file> <seconds> [part of a mic name]
    // Read-only controller check, plus a mute on/off round trip on the named mic. Never sends keys.
    static int Check(string[] a)
    {
        var w = new StreamWriter(a[1]); w.AutoFlush = true;
        Action<string> log = s => { lock (w) w.WriteLine(DateTime.Now.ToString("HH:mm:ss.fff ") + s); };
        int p, q;
        byte[] data = { 46, 0, 1, 0, 0, 7 };
        byte[] f = Proto.Build(2, 4, 1, 3, data);
        byte[] back = Proto.Parse(f, 0, f.Length, out p, out q);
        log("framing: " + (back != null && BitConverter.ToString(back) == BitConverter.ToString(data) && p == 1 && q == 3 ? "OK" : "FAIL"));
        log("INPUT struct size (must be 40): " + Keyboard.InputSize + ", default key: " + Keyboard.Name(0x2F, false));
        string def;
        foreach (Mic m in Mics.All(out def))
        {
            log("mic: " + m.Name + (m.Id == def ? " [default communications]" : "") + " muted=" + Mics.Get(m.Id));
            if (a.Length > 3 && m.Name.IndexOf(a[3], StringComparison.OrdinalIgnoreCase) >= 0)
            {
                bool was = Mics.Get(m.Id);
                Mics.Set(m.Id, !was); bool flipped = Mics.Get(m.Id) == !was;
                Mics.Set(m.Id, was); log("  mute round trip: " + (flipped && Mics.Get(m.Id) == was ? "OK" : "FAIL"));
            }
        }
        var c = new Controller(); c.Log = log; c.LogRaw = true; Hid.Trace = log;
        c.Start(); Thread.Sleep(int.Parse(a[2]) * 1000); c.Stop();
        log("done"); w.Close();
        return 0;
    }
}
