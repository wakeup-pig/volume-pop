using System.Runtime.InteropServices;

namespace VolumePop.Services;

/// <summary>
/// Minimal IPolicyConfig wrapper (Windows 7–11) used to change the default
/// playback / recording endpoint, because Core Audio has no managed API for it.
/// </summary>
public static class PolicyConfig
{
    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class PolicyConfigClient
    {
    }

    [Guid("f8679f50-850a-41cf-9c72-430f290290c8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(string pszDeviceName, IntPtr ppFormat);
        [PreserveSig] int GetDeviceFormat(string pszDeviceName, bool bDefault, IntPtr ppFormat);
        [PreserveSig] int ResetDeviceFormat(string pszDeviceName);
        [PreserveSig] int SetDeviceFormat(string pszDeviceName, IntPtr pEndpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod(string pszDeviceName, bool bDefault, IntPtr pmftDefaultPeriod, IntPtr pmftMinimumPeriod);
        [PreserveSig] int SetProcessingPeriod(string pszDeviceName, IntPtr pmftPeriod);
        [PreserveSig] int GetShareMode(string pszDeviceName, IntPtr pMode);
        [PreserveSig] int SetShareMode(string pszDeviceName, IntPtr mode);
        [PreserveSig] int GetPropertyValue(string pszDeviceName, bool bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetPropertyValue(string pszDeviceName, bool bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetDefaultEndpoint(string pszDeviceName, int role);
        [PreserveSig] int SetEndpointVisibility(string pszDeviceName, bool bVisible);
    }

    /// <summary>Sets the endpoint as default for Console, Multimedia and Communications roles.</summary>
    public static bool SetDefaultEndpoint(string deviceId, bool capture)
    {
        try
        {
            var policy = (IPolicyConfig)new PolicyConfigClient();
            bool anyOk = false;
            for (int role = 0; role <= 2; role++)
            {
                int hr = policy.SetDefaultEndpoint(deviceId, role);
                if (hr == 0) anyOk = true;
            }
            return anyOk;
        }
        catch
        {
            return false;
        }
    }
}
