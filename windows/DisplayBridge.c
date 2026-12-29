#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <swdevice.h>

__declspec(dllexport) int WINAPI DisplayBridgeVersion(void)
{
    return 1;
}

// SwDeviceCreate pins the module that owns the callback. A managed callback
// thunk has no native module on some builds of Windows (ERROR_MOD_NOT_FOUND).
// No context or managed objects survive a cancellation. The caller checks the
// actual active output, since PnP completion alone doesn't mean it's ready.
static void WINAPI Created(HSWDEVICE device, HRESULT result, void *context, PCWSTR id)
{
    (void)device;
    (void)result;
    (void)context;
    (void)id;
}

__declspec(dllexport) HRESULT WINAPI ConnectDisplay(HSWDEVICE *device)
{
    SW_DEVICE_CREATE_INFO info = { 0 };
    info.cbSize = sizeof(info);
    info.pszInstanceId = L"Monitor01";
    info.pszzHardwareIds = L"MttVDD\0";
    info.pszDeviceDescription = L"MyLink Virtual Display";
    info.CapabilityFlags = SWDeviceCapabilitiesRemovable | SWDeviceCapabilitiesDriverRequired;
    return SwDeviceCreate(L"MyLinkDisplay", L"HTREE\\ROOT\\0", &info, 0, NULL, Created, NULL, device);
}

// A clean install can default to 800 x 600. Do not write a permanent mode
// or change the resolution of a hardware display.
__declspec(dllexport) void WINAPI PreferFullHD(void)
{
    DISPLAY_DEVICEW gpu = { 0 };
    gpu.cb = sizeof(gpu);
    for (DWORD i = 0; EnumDisplayDevicesW(NULL, i, &gpu, 0); ++i)
    {
        if (!(gpu.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) ||
            lstrcmpW(gpu.DeviceString, L"Virtual Display Driver") != 0) continue;
        DEVMODEW mode = { 0 };
        mode.dmSize = sizeof(mode);
        if (!EnumDisplaySettingsW(gpu.DeviceName, ENUM_CURRENT_SETTINGS, &mode) ||
            (mode.dmPelsWidth >= 1920 && mode.dmPelsHeight >= 1080)) return;
        mode.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;
        mode.dmPelsWidth = 1920;
        mode.dmPelsHeight = 1080;
        mode.dmDisplayFrequency = 60;
        if (ChangeDisplaySettingsExW(gpu.DeviceName, &mode, NULL, CDS_TEST, NULL) == DISP_CHANGE_SUCCESSFUL)
            ChangeDisplaySettingsExW(gpu.DeviceName, &mode, NULL, 0, NULL);
        return;
    }
}
