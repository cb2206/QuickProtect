using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace QuickProtect.App.Platform;

/// <summary>
/// The few calls into <c>Windows.UI.Notifications</c> an alert needs. Written
/// out by hand because the packages that wrap them (or targeting
/// <c>net10.0-windows10…</c>) would split the one build for Windows and Linux.
/// Interface ids and method order are those of the Windows SDK's
/// <c>windows.ui.notifications.idl</c> and <c>windows.data.xml.dom.idl</c>.
/// </summary>
[SupportedOSPlatform("windows10.0.17763")]
internal static unsafe class WindowsToasts
{
    /// <summary><c>NotificationSetting</c>.</summary>
    public enum Setting { Enabled = 0, DisabledForApplication, DisabledForUser, DisabledByGroupPolicy, DisabledByManifest }

    private const string ManagerClass = "Windows.UI.Notifications.ToastNotificationManager";
    private const string ToastClass = "Windows.UI.Notifications.ToastNotification";
    private const string XmlClass = "Windows.Data.Xml.Dom.XmlDocument";

    private static readonly Guid ManagerStatics = new("50ac103f-d235-4598-bbef-98fe4d1a3ad4");
    private static readonly Guid ManagerStatics2 = new("7ab93c52-0e48-4750-ba9d-1a4113981847");
    private static readonly Guid History2 = new("3bc3d253-2f31-4092-9129-8ad5abf067da");
    private static readonly Guid ToastFactory = new("04124b20-82c6-4229-b109-fd9ed4662b53");
    private static readonly Guid Toast2 = new("9dfb9fd1-143a-490e-90bf-b9fba7132de7");
    private static readonly Guid XmlDocument = new("f7f3a506-1e87-42d6-bcfb-b8c809fa5494");
    private static readonly Guid XmlDocumentIO = new("6cd0e74e-ee65-4489-9ebf-ca43e87ba637");

    // Method slots: 0-2 are IUnknown's, 3-5 IInspectable's.
    private const int QueryInterface = 0, Release = 2, First = 6;

    /// <summary>Windows doesn't know the app id (yet).</summary>
    private const int ElementNotFound = unchecked((int)0x80070490);

    /// <param name="appId">Null for a packaged app, whose package is its identity.</param>
    public static void Show(string? appId, string xml, string tag, string group)
    {
        using var notifier = CreateNotifier(appId);
        using var toast = CreateToast(xml);
        using (var tagged = toast.As(Toast2))
        {
            using var tagText = new HString(tag);
            using var groupText = new HString(group);
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)tagged.Slot(First))(tagged.Pointer, tagText.Handle));
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)tagged.Slot(First + 2))(tagged.Pointer, groupText.Handle));
        }
        Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)notifier.Slot(First))(notifier.Pointer, toast.Pointer));
    }

    /// <summary>Whether the user lets this app show any. An app id Windows hasn't seen yet counts as enabled.</summary>
    public static Setting GetSetting(string? appId)
    {
        using var notifier = CreateNotifier(appId);
        int setting;
        var result = ((delegate* unmanaged[Stdcall]<nint, int*, int>)notifier.Slot(First + 2))(notifier.Pointer, &setting);
        if (result == ElementNotFound) return Setting.Enabled;
        Check(result);
        return (Setting)setting;
    }

    /// <summary>How many of the app's toasts are in the notification center (for the tests).</summary>
    public static int CountInHistory(string appId)
    {
        using var id = new HString(appId);
        using var statics = Factory(ManagerClass, ManagerStatics2);
        nint pointer;
        Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)statics.Slot(First))(statics.Pointer, &pointer));
        using var history = new ComObject(pointer);
        using var history2 = history.As(History2);
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)history2.Slot(First + 1))(history2.Pointer, id.Handle, &pointer));
        using var list = new ComObject(pointer); // IVectorView: GetAt, then Size
        uint count;
        Check(((delegate* unmanaged[Stdcall]<nint, uint*, int>)list.Slot(First + 1))(list.Pointer, &count));
        return (int)count;
    }

    private static ComObject CreateNotifier(string? appId)
    {
        using var statics = Factory(ManagerClass, ManagerStatics);
        nint notifier;
        if (appId == null)
        {
            Check(((delegate* unmanaged[Stdcall]<nint, nint*, int>)statics.Slot(First))(statics.Pointer, &notifier));
        }
        else
        {
            using var id = new HString(appId);
            Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)statics.Slot(First + 1))(statics.Pointer, id.Handle, &notifier));
        }
        return new ComObject(notifier);
    }

    private static ComObject CreateToast(string xml)
    {
        EnsureApartment();
        nint pointer;
        using (var name = new HString(XmlClass)) Check(RoActivateInstance(name.Handle, &pointer));
        using var inspectable = new ComObject(pointer);
        using (var io = inspectable.As(XmlDocumentIO))
        {
            using var text = new HString(xml);
            Check(((delegate* unmanaged[Stdcall]<nint, nint, int>)io.Slot(First))(io.Pointer, text.Handle));
        }
        using var document = inspectable.As(XmlDocument);
        using var factory = Factory(ToastClass, ToastFactory);
        Check(((delegate* unmanaged[Stdcall]<nint, nint, nint*, int>)factory.Slot(First))(factory.Pointer, document.Pointer, &pointer));
        return new ComObject(pointer);
    }

    private static ComObject Factory(string className, Guid iid)
    {
        EnsureApartment();
        using var name = new HString(className);
        nint pointer;
        Check(RoGetActivationFactory(name.Handle, &iid, &pointer));
        return new ComObject(pointer);
    }

    private static int _apartment;

    /// <summary>Keeps COM's multithreaded apartment up, which every pool thread then belongs to.</summary>
    private static void EnsureApartment()
    {
        if (Volatile.Read(ref _apartment) == 1) return;
        nint cookie;
        Check(CoIncrementMTAUsage(&cookie));
        // Only now, so a failure is tried again. Two threads at once just count it twice.
        Volatile.Write(ref _apartment, 1);
    }

    private static void Check(int result) => Marshal.ThrowExceptionForHR(result);

    private readonly struct ComObject(nint pointer) : IDisposable
    {
        public nint Pointer { get; } = pointer;
        public void* Slot(int index) => (*(void***)Pointer)[index];

        public ComObject As(Guid iid)
        {
            nint other;
            Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)Slot(QueryInterface))(Pointer, &iid, &other));
            return new ComObject(other);
        }

        public void Dispose()
        {
            if (Pointer != 0) _ = ((delegate* unmanaged[Stdcall]<nint, uint>)Slot(Release))(Pointer);
        }
    }

    private readonly struct HString : IDisposable
    {
        public nint Handle { get; }

        public HString(string text)
        {
            nint handle;
            fixed (char* p = text) Check(WindowsCreateString(p, (uint)text.Length, &handle));
            Handle = handle;
        }

        public void Dispose() => _ = WindowsDeleteString(Handle);
    }

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoGetActivationFactory(nint className, Guid* iid, nint* factory);
    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int RoActivateInstance(nint className, nint* instance);
    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsCreateString(char* text, uint length, nint* handle);
    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(nint handle);
    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int CoIncrementMTAUsage(nint* cookie);
}
