using System.Runtime.InteropServices;

namespace Doorman.App.Services;

/// <summary>
/// Gives the main window its own taskbar identity (AppUserModelID) with an explicit icon.
/// Registering for Windows notifications (AppNotificationManager.Register) sets a generated AppUserModelID
/// on the whole process; without a shortcut for that id, the taskbar shows the generic application icon
/// instead of the window icon. Setting the id and the relaunch icon on the window itself fixes it.
/// </summary>
internal static partial class WindowIdentity
{
    private const string AppUserModelId = "Doorman.Desktop";
    private static readonly Guid AppUserModelFormat = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
    private static readonly Guid PropertyStoreId = new("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99");

    /// <param name="windowHandle">Main window.</param>
    /// <param name="iconFile">Full path of the .ico shown on the taskbar (the door, open or closed).</param>
    public static void Apply(IntPtr windowHandle, string iconFile)
    {
        var executable = Environment.ProcessPath;
        if (executable is null || SHGetPropertyStoreForWindow(windowHandle, PropertyStoreId, out var store) != 0)
        {
            return;
        }

        try
        {
            // The relaunch properties are only honoured when the id is set on the window too. The icon points to
            // the .ico file rather than the .exe so a stale entry in the Windows icon cache cannot win.
            SetString(store, 2, $"\"{executable}\"");          // PKEY_AppUserModel_RelaunchCommand
            SetString(store, 3, $"{iconFile},0");               // PKEY_AppUserModel_RelaunchIconResource
            SetString(store, 4, "Doorman");                     // PKEY_AppUserModel_RelaunchDisplayNameResource
            SetString(store, 5, AppUserModelId);                // PKEY_AppUserModel_ID
            store.Commit();
        }
        finally
        {
            Marshal.ReleaseComObject(store);
        }
    }

    private static void SetString(IPropertyStore store, uint propertyId, string value)
    {
        var key = new PropertyKey { FormatId = AppUserModelFormat, PropertyId = propertyId };
        var variant = new PropVariant { ValueType = 31 /* VT_LPWSTR */, Pointer = Marshal.StringToCoTaskMemUni(value) };
        try
        {
            store.SetValue(ref key, ref variant);
        }
        finally
        {
            Marshal.FreeCoTaskMem(variant.Pointer);
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, in Guid riid, out IPropertyStore store);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid FormatId;
        public uint PropertyId;
    }

    [StructLayout(LayoutKind.Explicit, Size = 16)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort ValueType;
        [FieldOffset(8)] public IntPtr Pointer;
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
        void SetValue(ref PropertyKey key, ref PropVariant value);
        void Commit();
    }
}
