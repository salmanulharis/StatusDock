using System.Runtime.InteropServices;
using StatusDock.Core.Taskbar;

namespace StatusDock.App.Interop;

/// <summary>
/// Minimal read-only UI Automation client over the native COM API. All elements and the three properties needed arrive in
/// one cross-process call (a cache request). The managed client made several calls per element, about 225 pipe writes for
/// every taskbar measurement, and loads extra assemblies. Slot numbers are from the Windows SDK's UIAutomationClient.h.
/// </summary>
internal static unsafe class UiaReader
{
    private const int TreeScopeDescendants = 4;
    private const int BoundingRectangleProperty = 30001, ClassNameProperty = 30012, IsOffscreenProperty = 30022;
    private static readonly Guid ClsidCuiAutomation = new("ff48dba4-60ef-4201-aa87-54103eef594e");
    private static readonly Guid IidIuiAutomation = new("30cbe57d-d9d0-452a-ab13-7ac5ac4825ee");

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(in Guid clsid, nint outer, uint context, in Guid iid, out nint instance);

    /// <summary>Every descendant of the window. Throws when UI Automation or the window is unavailable. Call from the thread pool (MTA).</summary>
    public static List<TaskbarElement> Descendants(nint hwnd)
    {
        nint automation = 0, root = 0, condition = 0, request = 0, found = 0;
        try
        {
            Check(CoCreateInstance(ClsidCuiAutomation, 0, 1 /* in-process */, IidIuiAutomation, out automation));
            Check(((delegate* unmanaged<nint, nint, nint*, int>)Slot(automation, 6))(automation, hwnd, &root)); // ElementFromHandle
            Check(((delegate* unmanaged<nint, nint*, int>)Slot(automation, 20))(automation, &request));         // CreateCacheRequest
            Check(((delegate* unmanaged<nint, nint*, int>)Slot(automation, 21))(automation, &condition));       // CreateTrueCondition
            var add = (delegate* unmanaged<nint, int, int>)Slot(request, 3);                                     // AddProperty
            Check(add(request, BoundingRectangleProperty));
            Check(add(request, ClassNameProperty));
            Check(add(request, IsOffscreenProperty));
            Check(((delegate* unmanaged<nint, int, int>)Slot(request, 11))(request, 0));                         // no live element references
            Check(((delegate* unmanaged<nint, int, nint, nint, nint*, int>)Slot(root, 8))(root, TreeScopeDescendants, condition, request, &found)); // FindAllBuildCache
            var list = new List<TaskbarElement>();
            if (found == 0) return list;
            int count;
            Check(((delegate* unmanaged<nint, int*, int>)Slot(found, 3))(found, &count));
            for (var i = 0; i < count; i++)
            {
                nint element = 0, name = 0;
                try
                {
                    Check(((delegate* unmanaged<nint, int, nint*, int>)Slot(found, 4))(found, i, &element));
                    NativeMethods.RECT r;
                    int offscreen;
                    if (((delegate* unmanaged<nint, NativeMethods.RECT*, int>)Slot(element, 75))(element, &r) < 0) continue;
                    if (((delegate* unmanaged<nint, int*, int>)Slot(element, 70))(element, &offscreen) < 0) offscreen = 0;
                    if (((delegate* unmanaged<nint, nint*, int>)Slot(element, 62))(element, &name) < 0) name = 0;
                    list.Add(new TaskbarElement(name == 0 ? "" : Marshal.PtrToStringBSTR(name), new PxRect(r.Left, r.Top, r.Right, r.Bottom), offscreen != 0));
                }
                finally
                {
                    if (name != 0) Marshal.FreeBSTR(name);
                    Release(element);
                }
            }
            return list;
        }
        finally
        {
            Release(found); Release(condition); Release(request); Release(root); Release(automation);
        }
    }

    private static void* Slot(nint instance, int index) => (*(void***)instance)[index];
    private static void Check(int hr) => Marshal.ThrowExceptionForHR(hr);
    private static void Release(nint p) { if (p != 0) Marshal.Release(p); }
}
