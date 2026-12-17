using System;
using System.Runtime.InteropServices;

namespace SonarAPOSettingsControl;

// Source-level COM interop declarations for the SteelSeries Sonar settings API
// (Sonar.APOAPI.dll). They replace the vendor-shipped
// Interop.SonarAPOSettingsControl.dll, which cannot be redistributed.
//
// - The method order in each interface MUST match the COM vtable exactly.
//   Members not called by ApoController keep their slot with placeholder
//   signatures, marked "unused".
// - Do NOT add [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]: the
//   vendor interop assembly omitted it, so the runtime uses the default dual
//   layout (IDispatch slots precede the custom ones). Declaring IUnknown
//   shifts every slot and crashes inside Sonar.APOAPI.dll.

[ComImport]
[Guid("40076C40-0E9C-4D14-9CF6-34839A766B8A")]
public interface IBasicControl
{
    // 0..12 (unused)
    void GetStreamCount(out int pnCount);
    void GetApplicationCount(out int pnCount);
    void GetApplication(int nIndex, IntPtr ppApplication);
    void AddApplication([MarshalAs(UnmanagedType.BStr)] string szName, IntPtr ppApplication);
    void RemoveApplication(IntPtr pApplication);
    void OpenApplication([MarshalAs(UnmanagedType.BStr)] string szApplicationFileName, IntPtr ppApplication);
    void OpenDefaultApplication(IntPtr ppApplication);
    void GetProfileCount(out int pnCount);
    void GetProfile(int nIndex, IntPtr ppProfile);
    void AddProfile([MarshalAs(UnmanagedType.BStr)] string szName, IntPtr ppProfile);
    void RemoveProfile(IntPtr pProfile);
    void OpenProfile(Guid id, IntPtr ppProfile);
    void OpenDefaultProfile(IntPtr ppProfile);

    // 13 (used): obtains the store that holds every APO setting.
    void OpenStore([MarshalAs(UnmanagedType.Interface)] out IStore ppStore);

    // 14..33 (unused)
    void GetSettingSource(int eSetting, out int peSource);
    void GetVUMeterEnergy(int eAudioChannel, int eDevice, out float pfEnergy);
    void GetFormFactorOverride([MarshalAs(UnmanagedType.BStr)] string bstrMMDeviceId, out int pAudioGraphFormFactorOverride);
    void SetFormFactorOverride([MarshalAs(UnmanagedType.BStr)] string bstrMMDeviceId, int audioGraphFormFactorOverride);
    void RegisterNotificationClient(IntPtr ppNotificationClient);
    void UnregisterNotificationClient(IntPtr ppNotificationClient);
    void OpenApplicationById(Guid id, IntPtr ppApplication);
    void DuplicateProfile(Guid sourceId, IntPtr ppNewProfile);
    void OpenEqPresetStore([MarshalAs(UnmanagedType.BStr)] string szName, IntPtr ppStore);
    void AddEqPreset([MarshalAs(UnmanagedType.BStr)] string szName);
    void GetCaptureEqPresetCount(out int plCount);
    void GetCaptureEqPresetName(int lIndex, out IntPtr pszName);
    void SetCurrentCaptureEqPreset([MarshalAs(UnmanagedType.BStr)] string szName);
    void GetCurrentCaptureEqPreset(out IntPtr pszName);
    void SetUseGlobalProfile(bool bUseGlobalProfile);
    void GetUseGlobalProfile(out bool pbUseGlobalProfile);
    void AddProfileFromGUID([MarshalAs(UnmanagedType.BStr)] string szName, Guid id, IntPtr ppProfile);
    void SetGlobalProfile(IntPtr pProfile);
    void GetGlobalProfile(IntPtr ppProfile);
    void AddApplicationWithId([MarshalAs(UnmanagedType.BStr)] string szName, Guid id, IntPtr ppApplication);

    // 34 (used): product id is the channel name, e.g. "Game", "ChatRender", ...
    void Initialize([MarshalAs(UnmanagedType.BStr)] string szProductId);

    // 35 (unused)
    void InitializeEx([MarshalAs(UnmanagedType.BStr)] string szCompanyName, [MarshalAs(UnmanagedType.BStr)] string szDllName, [MarshalAs(UnmanagedType.BStr)] string szProductId);
}

[ComImport]
[Guid("1191FCBC-AD6E-4991-992C-CA966DF163BC")]
public interface IStore
{
    // 0 (used)
    void GetSettingCount(out int pnCount);

    // 1 (used)
    void GetSetting(int nIndex, [MarshalAs(UnmanagedType.Interface)] out ISetting ppSetting);

    // 2..12 (unused)
    void OpenSetting(int eSetting, IntPtr ppSetting);
    void CanBeModified(out bool pbState);
    void ImportFromFile([MarshalAs(UnmanagedType.BStr)] string szPath);
    void ExportToFile([MarshalAs(UnmanagedType.BStr)] string szPath);
    void CreateShortStringArrayInstance(IntPtr aShStrings);
    void CreateShortStringArrayInstanceWSize(IntPtr aShStrings, int nCount);
    void DestroyShortStringArrayInstance(IntPtr aShStrings);
    void CreateByteArrayInstance(int nCount, IntPtr aByteArray);
    void DestroyByteArrayInstance(IntPtr aByteArray);
    void CreateFltCoupleArrayInstance(int nCount, IntPtr aByteArray);
    void DestroyFltCoupleArrayInstance(IntPtr aByteArray);
}

[ComImport]
[Guid("A108D082-10D7-11E4-9191-0800200C9A66")]
public interface ISetting
{
    // 0..5 (unused)
    void GetSetting(out int peSetting);
    void GetType(out int peType);
    void GetState(out bool pvbState);
    void GetClass(out int peClass);
    void GetDevice(out int peDevice);
    void GetSource(out int peSource);

    // 6 (used)
    void GetName([MarshalAs(UnmanagedType.BStr)] out string psName);

    // 7..9 (unused)
    void GetBoolTraits(out bool pvbDef);
    void GetLongTraits(out int plDef, out int plMin, out int plMax);
    void GetFloatTraits(out float pfDef, out float pfMin, out float pfMax);

    // 10..13 (used)
    void GetBoolSetting(out bool pvbValue);
    void GetLongSetting(out int plValue);
    void GetFloatSetting(out float pfValue);
    void GetStringSetting([MarshalAs(UnmanagedType.BStr)] out string psValue);

    // 14..17 (unused)
    void GetFltArraySetting(IntPtr pFloatArray);
    void GetFltCoupleArraySetting(IntPtr pfCplArray);
    void GetStringArraySetting(IntPtr pbstrStringArray);
    void GetByteArraySetting(IntPtr pByteArray);

    // 18..21 (used)
    void SetBoolSetting(bool bValue);
    void SetLongSetting(int lValue);
    void SetFloatSetting(float fValue);
    void SetStringSetting([MarshalAs(UnmanagedType.BStr)] string sValue);

    // 22..27 (unused)
    void SetFltArraySetting(IntPtr floatArray);
    void SetFltCoupleArraySetting(IntPtr fCplArray);
    void SetStringArraySetting(IntPtr bstrString);
    void SetByteArraySetting(IntPtr byteArray);
    void CanBeReset(out bool pbState);
    void Reset();
}

[ComImport]
[Guid("40076C40-0E9C-4D14-9CF6-34839A766B8A")]
public interface BasicControl : IBasicControl { }

