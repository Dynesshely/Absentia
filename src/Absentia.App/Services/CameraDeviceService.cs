using System.Globalization;
using System.Runtime.InteropServices;
using Absentia.App.Localization;
using Absentia.Core;

namespace Absentia.App.Services;

/// <summary>一个视频输入设备（DirectShow 枚举顺序即 DSHOW 设备索引）。</summary>
public sealed record CameraDevice(int Index, string DisplayName, string? DevicePath)
{
    public override string ToString() => DisplayName;
}

public interface ICameraDeviceProvider
{
    /// <summary>最近一次枚举失败的原因（成功时为 null）。</summary>
    string? LastError { get; }

    /// <summary>按 DirectShow 枚举顺序返回视频输入设备；枚举失败返回空列表（调用方应回退成手动输入序号）。</summary>
    IReadOnlyList<CameraDevice> Enumerate();
}

/// <summary>
/// 手写 COM interop 枚举视频输入设备，不引第三方库：
///   ICreateDevEnum → CreateClassEnumerator(CLSID_VideoInputDeviceCategory) → IEnumMoniker
///   → IMoniker::BindToStorage(IPropertyBag) → Read("FriendlyName")
/// DirectShow 的枚举顺序与 OpenCV DSHOW 后端的 index 一致；MSMF 后端顺序可能不同。
/// </summary>
public sealed class CameraDeviceProvider : ICameraDeviceProvider
{
    // 注意：DirectShow 设备枚举用的 GUID 族是 -00A0C911CE86（不是 MIT 的 -00A0C9118E1B）
    private static readonly Guid ClsidSystemDeviceEnum = new("62BE5D10-60EB-11D0-BD3B-00A0C911CE86");
    private static readonly Guid ClsidVideoInputDeviceCategory = new("860BB310-5D01-11D0-BD3B-00A0C911CE86");
    private static readonly Guid IidPropertyBag = new("55272A00-42CB-11CE-8135-00AA004BB851");

    public string? LastError { get; private set; }

    public IReadOnlyList<CameraDevice> Enumerate()
    {
        LastError = null;
        var devices = new List<CameraDevice>();
        IEnumMoniker? enumerator = null;

        try
        {
            var type = Type.GetTypeFromCLSID(ClsidSystemDeviceEnum);
            if (type is null)
                return devices;

            var deviceEnum = (ICreateDevEnum)Activator.CreateInstance(type)!;
            try
            {
                var category = ClsidVideoInputDeviceCategory;
                var hr = deviceEnum.CreateClassEnumerator(ref category, out enumerator, 0);
                // S_FALSE(1) = 该类目下没有设备；S_OK(0) = 至少一个
                if (hr != 0 || enumerator is null)
                {
                    LastError = Loc.Format("camera.error.createClassEnumeratorFormat", hr.ToString("X8", CultureInfo.InvariantCulture));
                    Log.Warn("DirectShow 未枚举到视频输入设备（" + LastError + "）");
                    return devices;
                }

                var index = 0;
                IMoniker? moniker = null;
                while (enumerator.Next(1, out moniker, out var fetched) == 0 && fetched == 1 && moniker is not null)
                {
                    try
                    {
                        var friendlyName = ReadFriendlyName(moniker) ?? ReadDevicePath(moniker) ?? Loc.Format("camera.deviceFallbackNameFormat", index);
                        var devicePath = ReadDevicePath(moniker);
                        devices.Add(new CameraDevice(index, $"{friendlyName} ({index})", devicePath));
                    }
                    finally
                    {
                        Release(moniker);
                        moniker = null;
                    }

                    index++;
                }
            }
            finally
            {
                Release(deviceEnum);
            }
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            Log.Warn("DirectShow 设备枚举失败：" + ex.Message);
        }
        finally
        {
            if (enumerator is not null)
                Release(enumerator);
        }

        Log.Info($"DirectShow 枚举到 {devices.Count} 个视频输入设备");
        return devices;
    }

    private static string? ReadFriendlyName(IMoniker moniker)
        => ReadProperty(moniker, "FriendlyName");

    private static string? ReadDevicePath(IMoniker moniker)
        => ReadProperty(moniker, "DevicePath");

    private static string? ReadProperty(IMoniker moniker, string propertyName)
    {
        object? bagObject = null;
        try
        {
            var iid = IidPropertyBag;
            moniker.BindToStorage(null, null, ref iid, out bagObject);
            if (bagObject is not IPropertyBag bag)
                return null;

            try
            {
                object? value = null;
                var hr = bag.Read(propertyName, ref value, IntPtr.Zero);
                if (hr != 0)
                    return null;

                var text = value as string;
                return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
            }
            finally
            {
                Release(bag);
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"读取 DirectShow 属性 {propertyName} 失败：" + ex.Message);
            return null;
        }
        finally
        {
            if (bagObject is not null)
                Release(bagObject);
        }
    }

    private static void Release(object? comObject)
    {
        if (comObject is null || !Marshal.IsComObject(comObject))
            return;

        try
        {
            Marshal.ReleaseComObject(comObject);
        }
        catch
        {
            // 释放失败不影响枚举结果
        }
    }

    [ComImport]
    [Guid("29840822-5B84-11D0-BD3B-00A0C911CE86")]   // IID_ICreateDevEnum（注意不是 CLSID_SystemDeviceEnum）
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICreateDevEnum
    {
        [PreserveSig]
        int CreateClassEnumerator(
            [In] ref Guid pType,
            [MarshalAs(UnmanagedType.Interface)] out IEnumMoniker? ppEnumMoniker,
            int dwFlags);
    }

    [ComImport]
    [Guid("00000102-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IEnumMoniker
    {
        [PreserveSig]
        int Next(
            int celt,
            [MarshalAs(UnmanagedType.Interface)] out IMoniker? rgelt,
            out int pceltFetched);

        [PreserveSig]
        int Skip(int celt);

        [PreserveSig]
        int Reset();

        [PreserveSig]
        int Clone([MarshalAs(UnmanagedType.Interface)] out IEnumMoniker? ppenum);
    }

    /// <summary>
    /// IMoniker 的 vtable 前段：IPersist::GetClassID + IPersistStream 四个方法 + BindToObject/BindToStorage。
    /// 后面用不到的方法不必声明（不能跳过前段，否则槽位会错）。
    /// </summary>
    [ComImport]
    [Guid("0000000f-0000-0000-C000-000000000046")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMoniker
    {
        void GetClassID(out Guid pClassID);

        [PreserveSig]
        int IsDirty();

        void Load([MarshalAs(UnmanagedType.Interface)] object pStm);

        void Save([MarshalAs(UnmanagedType.Interface)] object pStm, [MarshalAs(UnmanagedType.Bool)] bool fClearDirty);

        void GetSizeMax(out long pcbSize);

        void BindToObject(
            [MarshalAs(UnmanagedType.Interface)] object? pbc,
            [MarshalAs(UnmanagedType.Interface)] object? pmkToLeft,
            [In] ref Guid riidResult,
            [MarshalAs(UnmanagedType.Interface)] out object ppvResult);

        void BindToStorage(
            [MarshalAs(UnmanagedType.Interface)] object? pbc,
            [MarshalAs(UnmanagedType.Interface)] object? pmkToLeft,
            [In] ref Guid riid,
            [MarshalAs(UnmanagedType.Interface)] out object ppvObj);
    }

    [ComImport]
    [Guid("55272A00-42CB-11CE-8135-00AA004BB851")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyBag
    {
        [PreserveSig]
        int Read(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPropName,
            [MarshalAs(UnmanagedType.Struct)] ref object? pVar,
            IntPtr pErrorLog);

        [PreserveSig]
        int Write(
            [MarshalAs(UnmanagedType.LPWStr)] string pszPropName,
            [MarshalAs(UnmanagedType.Struct)] ref object pVar);
    }
}
