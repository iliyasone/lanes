using System.Diagnostics;
using System.Runtime.InteropServices;
using Accessibility;
using Lanes.Core;
using static Lanes.Native;

namespace Lanes;

// A Chromium page exposes a Microsoft Active Accessibility document on a child
// HWND. accDoDefaultAction calls the control itself. A posted WM_LBUTTONDOWN,
// even one sent to a disabled frame, can still activate the browser in response.
static class AgentPage
{
    [DllImport("oleacc.dll")] static extern int AccessibleObjectFromWindow(IntPtr h, uint id, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IAccessible client);
    [DllImport("oleacc.dll")] static extern int AccessibleChildren(IAccessible parent, int first, int count,
        [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] object[] children, out int obtained);

    // Chromium exposes a switch as a Button with a UIA toggle action, but as
    // ROLE_SYSTEM_CHECKBUTTON through MSAA, the interface used to invoke it.
    const int Document = 15, Link = 30, Text = 41, Button = 43, CheckButton = 44;

    static IEnumerable<IntPtr> Renderers(IntPtr h, uint pid) => AgentControls.Children(h).Where(w =>
        ClassName(w) == "Chrome_RenderWidgetHostHWND" && IsWindowVisible(w)
        && GetWindowThreadProcessId(w, out uint owner) != 0 && owner == pid);

    public static IntPtr ObservedRenderer(AgentTarget target)
    {
        var visible = Renderers((IntPtr)target.Window, target.Pid).Take(2).ToArray();
        return visible.Length == 1 ? visible[0] : IntPtr.Zero;
    }

    static (IntPtr Renderer, IAccessible Document) Page(IntPtr h, uint pid, string url)
    {
        var iid = typeof(IAccessible).GUID;
        (IntPtr, IAccessible)? page = null;
        foreach (var w in Renderers(h, pid))
        {
            if (AccessibleObjectFromWindow(w, 0xFFFFFFFC /* OBJID_CLIENT */, ref iid, out var doc) != 0
                || doc == null || Convert.ToInt32(doc.get_accRole(0)) != Document || doc.get_accValue(0) != url) continue;
            if (page != null) throw new InvalidOperationException("More than one document matched.");
            page = (w, doc);
        }
        return page ?? throw new InvalidOperationException("The document changed or has no accessible page.");
    }

    static bool Matches(IAccessible e, AgentElement element)
    {
        if (e.get_accName(0) != element.Label) return false;
        int role = Convert.ToInt32(e.get_accRole(0));
        if (element.Link != null ? role != Link || e.get_accValue(0) != element.Link : role is not (Button or CheckButton or Text))
            return false;
        if ((Convert.ToInt32(e.get_accState(0)) & 1 /* STATE_SYSTEM_UNAVAILABLE */) != 0 ||
            string.IsNullOrWhiteSpace(e.get_accDefaultAction(0))) return false;
        if (element.Frame == null) return true;
        e.accLocation(out int x, out int y, out int width, out int height, 0);
        return element.Frame == new AgentFrame(x, y, width, height);
    }

    static IAccessible Resolve(IAccessible page, AgentElement wanted)
    {
        var identity = wanted.ForLookup();
        var clock = Stopwatch.StartNew();
        int visited = 0;
        IAccessible? found = null;
        void Visit(IAccessible e, int depth)
        {
            if (++visited > 6000 || depth > 55 || clock.ElapsedMilliseconds > 12000)
                throw new InvalidOperationException("Accessible page is too large or slow. No action sent.");
            // An embedded document has its own URL and may be a different origin.
            int role = Convert.ToInt32(e.get_accRole(0));
            if (depth > 0 && role == Document) return;
            if (Matches(e, identity))
            {
                if (found != null) throw new InvalidOperationException("More than one matching control. Choose a unique action.");
                found = e;
                return;
            }
            // Text inside a link can have its own default action. It cannot
            // stand in for the link and bypass its destination check.
            if (role == Link) return;
            int count = e.accChildCount;
            if (count == 0) return;
            if (count < 0 || count > 6000 - visited) throw new InvalidOperationException("Too many child controls.");
            var children = new object[count];
            if (AccessibleChildren(e, 0, count, children, out int obtained) != 0 || obtained != count)
                throw new InvalidOperationException("Page changed. Read the window again.");
            foreach (var item in children)
                if (item is IAccessible child) Visit(child, depth + 1);
        }
        Visit(page, 0);
        return found ?? throw new InvalidOperationException("No matching link, button or switch. Refresh get_window_state.");
    }

    public static object Invoke(AgentTarget target, Guid desktop, AgentElement element, IntPtr? observed = null)
    {
        element.CheckBackground();
        var h = (IntPtr)target.Window;
        if (string.IsNullOrWhiteSpace(element.Label) || string.IsNullOrWhiteSpace(element.Document))
            throw new ArgumentException("A document and an exact label are required.");
        AgentDesktops.Read();
        AgentDesktops.Verify(h, target.Pid, desktop);
        if (Desktops.OnCurrent(h)) throw new InvalidOperationException("Use Cua on the current desktop.");
        var (renderer, page) = Page(h, target.Pid, element.Document);
        if (observed.HasValue && observed != renderer)
            throw new InvalidOperationException("The page changed. Refresh get_window_state.");
        // Search before disabling the frame; only hold it across the actual call.
        var match = Resolve(page, element);
        var guard = BackgroundWindow.Acquire(target, expected: desktop)
            ?? throw new InvalidOperationException("The user moved to this desktop.");
        using (guard)
        {
            // A tab can move while MSAA is walking the tree. A fresh COM
            // proxy need not have reference equality with the old proxy.
            if (Page(h, target.Pid, element.Document).Renderer != renderer || !IsChild(h, renderer)
                || !guard.Holds(renderer) || !guard.Holds(h) || !Matches(match, element) || page.get_accValue(0) != element.Document
                || Desktops.WindowDesktop(h) != desktop || Desktops.OnCurrent(h))
                throw new InvalidOperationException("Target changed. No action sent.");
            try { match.accDoDefaultAction(0); }
            catch (Exception e)
            {
                throw new DeliveryUncertain("accessibility_error", e);
            }
        }
        if (guard.Status != "guarded")
            throw new DeliveryUncertain(guard.Status);
        return new { sent = true, status = guard.Status, effect = "unverified", delivery = "msaa" };
    }
}
