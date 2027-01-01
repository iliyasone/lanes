// Compiled only by windows-driver-smoke.py. This form has no browser or driver dependency.
using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

sealed class LaunchFixture : Form
{
    // Simulate the renderer's Win32 boundary. The only way to press the
    // button is to find it in the document and invoke its MSAA action.
    [ComVisible(true)]
    sealed class Node : AccessibleObject
    {
        readonly LaunchFixture owner;
        readonly Node[] children;
        readonly string value;
        public Node(LaunchFixture form, string id, params Node[] items)
        {
            owner = form;
            value = id;
            children = items;
        }
        bool Button { get { return children.Length == 0; } }
        public override int GetChildCount() { return children.Length; }
        public override AccessibleObject GetChild(int i) { return i >= 0 && i < children.Length ? children[i] : null; }
        public override Rectangle Bounds { get { return new Rectangle(15, value == "Second" ? 50 : 15, 90, 20); } }
        public override string Name { get { return !Button ? "Sample" : value == "Run" || value == "Switch" || value == "Contact" ? value : "Duplicate"; } }
        public override string Value { get { return Button ? "" : value; } }
        public override AccessibleRole Role { get { return value.StartsWith("mailto:") ? AccessibleRole.Link :
            value == "Contact" ? AccessibleRole.Text : value == "Switch" ? AccessibleRole.CheckButton :
            Button ? AccessibleRole.PushButton : AccessibleRole.Document; } }
        public override string DefaultAction { get { return Button ? "press" : ""; } }
        public override void DoDefaultAction()
        {
            if (value == "Switch") owner.Text = owner.Text == "Page action received" ? "Toggle received" : "Unexpected input";
            else if (value != "Run") owner.Text = value;
            else if (owner.Text == "Hidden launch test") owner.Text = "Page action received";
            else owner.Text = "Unexpected input";
        }
    }

    delegate IntPtr Proc(IntPtr h, int msg, IntPtr wp, IntPtr lp);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WindowClass
    {
        public int style;
        public Proc proc;
        public int classBytes, windowBytes;
        public IntPtr module, icon, cursor, brush;
        public string menu, name;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern ushort RegisterClass(ref WindowClass wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr DefWindowProc(IntPtr h, int msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateWindowEx(int ex, string cls, string title,
        int style, int x, int y, int w, int height, IntPtr parent, IntPtr id, IntPtr module, IntPtr data);
    [DllImport("oleacc.dll")] static extern IntPtr LresultFromObject(ref Guid iid, IntPtr wp,
        [MarshalAs(UnmanagedType.Interface)] object obj);

    static Proc handler;
    void CreateDocument()
    {
        // The iframe has its own Run. Two rows have identically labeled buttons.
        var doc = new Node(this, "https://example.org/", new Node(this, "Run"),
            new Node(this, "https://example.net/", new Node(this, "Run")),
            new Node(this, "mailto:hello@example.org", new Node(this, "Contact")),
            new Node(this, "First"), new Node(this, "Second"), new Node(this, "Switch"));
        handler = delegate(IntPtr h, int msg, IntPtr wp, IntPtr lp)
        {
            if (msg == 0x003d && unchecked((int)lp.ToInt64()) == -4) // WM_GETOBJECT, OBJID_CLIENT
            {
                var iid = typeof(Accessibility.IAccessible).GUID;
                return LresultFromObject(ref iid, wp, doc);
            }
            return DefWindowProc(h, msg, wp, lp);
        };
        var wc = new WindowClass { name = "Chrome_RenderWidgetHostHWND", proc = handler,
            module = Marshal.GetHINSTANCE(GetType().Module) };
        if (RegisterClass(ref wc) == 0 || CreateWindowEx(0, wc.name, "", 0x50000000, 0, 0, 200, 100,
            Handle, IntPtr.Zero, wc.module, IntPtr.Zero) == IntPtr.Zero) throw new InvalidOperationException();
    }

    protected override bool ShowWithoutActivation { get { return true; } }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x001C /* WM_ACTIVATEAPP */ && m.WParam != IntPtr.Zero) Text = "Unexpected activation";
        base.WndProc(ref m);
    }

    [STAThread]
    static void Main()
    {
        using (var form = new LaunchFixture())
        using (var timer = new Timer { Interval = 15000 })
        {
            form.Text = "Hidden launch test";
            form.StartPosition = FormStartPosition.Manual;
            form.Bounds = new Rectangle(-18000, -18000, 400, 210);
            form.FormClosed += delegate { Application.ExitThread(); };
            timer.Tick += delegate { form.Close(); Application.ExitThread(); };
            timer.Start();
            // Create the HWND, then leave the first show to the launcher.
            form.CreateDocument();
            Application.Run();
        }
    }
}
