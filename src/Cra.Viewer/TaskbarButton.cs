using System.Runtime.InteropServices;

namespace Cra.Viewer;

/// <summary>
/// Gives a window a taskbar button of its own. The taskbar puts windows of one program together, and all of these belong to
/// cra-view. So each says that it is a program of its own, in the way Windows has for that (an AppUserModelID).
/// </summary>
static unsafe class TaskbarButton
{
    struct Key { public Guid Set; public int Id; }
    [StructLayout(LayoutKind.Explicit, Size = 24)]
    struct Value { [FieldOffset(0)] public ushort Type; [FieldOffset(8)] public nint Text; }

    static readonly Guid IID_IPropertyStore = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");
    static readonly Key AppId = new() { Set = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), Id = 5 };

    /// <summary>Call this before the window is shown, and with null before it goes: Windows doesn't clean up by itself.</summary>
    public static bool Name(nint window, string? name)
    {
        const ushort Empty = 0, String = 31 /* VT_LPWSTR */;
        if (SHGetPropertyStoreForWindow(window, in IID_IPropertyStore, out nint store) < 0) return false;
        try
        {
            var key = AppId;
            fixed (char* text = name)
            {
                var value = new Value { Type = name is null ? Empty : String, Text = (nint)text };
                return ((delegate* unmanaged<nint, Key*, Value*, int>)Slot(store, 6))(store, &key, &value) >= 0
                    && ((delegate* unmanaged<nint, int>)Slot(store, 7))(store) >= 0;
            }
        }
        finally { Marshal.Release(store); }
    }

    /// <summary>What a window calls itself, or null.</summary>
    internal static string? NameOf(nint window)
    {
        if (SHGetPropertyStoreForWindow(window, in IID_IPropertyStore, out nint store) < 0) return null;
        try
        {
            var key = AppId;
            Value value = default;
            if (((delegate* unmanaged<nint, Key*, Value*, int>)Slot(store, 5))(store, &key, &value) < 0) return null;
            string? name = value.Type == 31 ? Marshal.PtrToStringUni(value.Text) : null;
            PropVariantClear(&value);
            return name;
        }
        finally { Marshal.Release(store); }
    }

    static void* Slot(nint obj, int index) => (*(void***)obj)[index];

    [DllImport("shell32.dll")] static extern int SHGetPropertyStoreForWindow(nint hwnd, in Guid iid, out nint store);
    [DllImport("ole32.dll")] static extern int PropVariantClear(Value* value);
}
