using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Runtime.Versioning;

namespace Worklapse.Capture.Windows;

// The few parts of the UI Automation client COM API (UIAutomationClient.h) that reading a browser's address bar
// needs, used directly rather than through WPF's System.Windows.Automation, which would pull the WindowsDesktop
// framework into the recorder. COM vtables are positional: every method up to the last one used is declared, in
// order; the ones never called are placeholders.
//
// The interfaces are source-generated COM ([GeneratedComInterface], ComWrappers), which works compiled ahead of time;
// the runtime's built-in COM interop doesn't. It has no VARIANT marshalling, so VARIANTs are passed as Variant.

[GeneratedComInterface, Guid(Iid)]
internal partial interface IUIAutomation
{
    public const string Iid = "30cbe57d-d9d0-452a-ab13-7ac5ac4825ee";

    void CompareElements();
    void CompareRuntimeIds();
    void GetRootElement();
    IUIAutomationElement ElementFromHandle(nint hwnd);
    void ElementFromPoint();
    void GetFocusedElement();
    void GetRootElementBuildCache();
    void ElementFromHandleBuildCache();
    void ElementFromPointBuildCache();
    void GetFocusedElementBuildCache();
    void CreateTreeWalker();
    void get_ControlViewWalker();
    void get_ContentViewWalker();
    void get_RawViewWalker();
    void get_RawViewCondition();
    void get_ControlViewCondition();
    void get_ContentViewCondition();
    void CreateCacheRequest();
    void CreateTrueCondition();
    void CreateFalseCondition();
    IUIAutomationCondition CreatePropertyCondition(int propertyId, Variant value);
    void CreatePropertyConditionEx();
    IUIAutomationCondition CreateAndCondition(IUIAutomationCondition condition1, IUIAutomationCondition condition2);
}

[GeneratedComInterface, Guid("d22108aa-8ac5-49a5-837b-37bbb3d7591e")]
internal partial interface IUIAutomationElement
{
    void SetFocus();
    void GetRuntimeId();

    /// <summary>The first match in tree order, or null.</summary>
    IUIAutomationElement? FindFirst(int treeScope, IUIAutomationCondition condition);

    void FindAll();
    void FindFirstBuildCache();
    void FindAllBuildCache();
    void BuildUpdatedCache();

    /// <summary>The value, which the caller clears (<see cref="Variant.Take"/>).</summary>
    Variant GetCurrentPropertyValue(int propertyId);
}

[GeneratedComInterface, Guid("352ffba8-0973-437c-a61f-f64cafd81df9")]
internal partial interface IUIAutomationCondition;

/// <summary>
/// A COM VARIANT holding a string (BSTR), a bool or an int, the kinds UI Automation's properties used here take and
/// give: 16 bytes on 32-bit Windows, 24 on 64-bit.
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal partial struct Variant
{
    private const ushort Empty = 0, Int = 3, String = 8, Bool = 11;

    private ushort _type;
    private ushort _reserved1, _reserved2, _reserved3;
    private nint _value;
    private nint _record; // the second half of the largest member (a record's type info)

    public static Variant From(int value) => new() { _type = Int, _value = value };

    public static Variant From(bool value) => new() { _type = Bool, _value = value ? -1 : 0 }; // VARIANT_TRUE is -1

    /// <summary>A VARIANT owning a copy of the string; <see cref="Clear"/> frees it.</summary>
    public static Variant From(string value) => new() { _type = String, _value = Marshal.StringToBSTR(value) };

    /// <summary>The value as a string, bool or int (null for any other kind), clearing the VARIANT.</summary>
    [SupportedOSPlatform("windows")]
    public object? Take()
    {
        try
        {
            return _type switch
            {
                String => Marshal.PtrToStringBSTR(_value),
                Bool => (short)_value != 0,
                Int => (int)_value,
                _ => null,
            };
        }
        finally
        {
            Clear();
        }
    }

    [SupportedOSPlatform("windows")]
    public void Clear()
    {
        if (_type != Empty)
            Marshal.ThrowExceptionForHR(VariantClear(ref this));
    }

    [LibraryImport("oleaut32.dll")]
    private static partial int VariantClear(ref Variant variant);
}

internal static partial class Uia
{
    public const int TreeScopeDescendants = 4;

    public const int ControlTypePropertyId = 30003;
    public const int NamePropertyId = 30005;
    public const int HasKeyboardFocusPropertyId = 30008;
    public const int IsOffscreenPropertyId = 30022;
    public const int AutomationIdPropertyId = 30011;
    public const int ClassNamePropertyId = 30012;
    public const int ValueValuePropertyId = 30045;

    public const int DocumentControlTypeId = 50030;

    private const string CUIAutomationClass = "ff48dba4-60ef-4201-aa87-54103eef594e";
    private const int ClassContextInProcessServer = 1;

    /// <summary>A UI Automation client (CoCreateInstance of CUIAutomation).</summary>
    [SupportedOSPlatform("windows")]
    public static unsafe IUIAutomation Create()
    {
        Marshal.ThrowExceptionForHR(CoCreateInstance(new Guid(CUIAutomationClass), 0, ClassContextInProcessServer,
            new Guid(IUIAutomation.Iid), out var pointer));
        try
        {
            return ComInterfaceMarshaller<IUIAutomation>.ConvertToManaged((void*)pointer)!;
        }
        finally
        {
            Marshal.Release(pointer);
        }
    }

    /// <summary>A condition on a property's value; the value is copied, so it's cleared here.</summary>
    [SupportedOSPlatform("windows")]
    public static IUIAutomationCondition PropertyCondition(this IUIAutomation automation, int propertyId, Variant value)
    {
        try
        {
            return automation.CreatePropertyCondition(propertyId, value);
        }
        finally
        {
            value.Clear();
        }
    }

    /// <summary>A property's current value as a string, bool or int, or null.</summary>
    [SupportedOSPlatform("windows")]
    public static object? Property(this IUIAutomationElement element, int propertyId) =>
        element.GetCurrentPropertyValue(propertyId).Take();

    [LibraryImport("ole32.dll")]
    private static partial int CoCreateInstance(in Guid classId, nint outer, int classContext, in Guid interfaceId, out nint instance);
}

internal static class Com
{
    /// <summary>
    /// Lets go of a COM object now rather than when the garbage collector gets to it (Marshal.ReleaseComObject for
    /// source-generated COM): UI Automation elements hold on to parts of a browser's accessibility tree, and a WinRT
    /// bitmap a copy of the picture.
    /// </summary>
    public static void Release(object? comObject)
    {
        if (comObject is ComObject wrapper)
            wrapper.FinalRelease();
    }
}
