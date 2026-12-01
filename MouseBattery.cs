using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CambiaAudio;

/// <summary>Stato della batteria letto dal mouse.</summary>
readonly record struct MouseBatteryStatus(int Percent, bool Charging, int Millivolts);

/// <summary>
/// Legge la batteria del mouse VXE MAD R (chip Compx, VID 0x373B) con il protocollo HID del produttore,
/// che Windows non espone. Il protocollo non è documentato dal produttore: comando e formato della risposta
/// vengono dal progetto open source https://github.com/dkbednarczyk/madr (Apache-2.0).
/// Verificato su Windows 11 con il ricevitore 8K (PID 0x1040). Un aggiornamento del firmware può cambiarlo:
/// in quel caso la lettura restituisce semplicemente null.
/// </summary>
static partial class MouseBattery
{
    const ushort VendorUsagePage = 0xFF02;  // collezione HID del produttore che accetta i comandi
    const int ReportLength = 17;
    const byte CommandId = 0x08, CommandBattery = 0x04;
    static readonly string[] ProductIds = { "pid_1040" /* ricevitore 2,4 GHz */, "pid_103f" /* via cavo */ };

    /// <summary>Percorso dell'interfaccia comandi del mouse, o null se il mouse non è collegato.</summary>
    public static string? FindDevice()
    {
        HidD_GetHidGuid(out Guid hidGuid);
        foreach (string path in GetInterfacePaths(hidGuid))
        {
            string p = path.ToLowerInvariant();
            if (p.Contains("vid_373b") && p.Contains("&mi_01") && ProductIds.Any(p.Contains) && IsCommandInterface(path))
                return path;
        }
        return null;
    }

    /// <summary>
    /// Chiede lo stato della batteria. Restituisce null se il mouse non risponde in tempo:
    /// succede quando è in standby (il ricevitore accetta il comando ma non risponde).
    /// </summary>
    public static async Task<MouseBatteryStatus?> ReadAsync(string devicePath, int timeoutMs = 500)
    {
        using SafeFileHandle handle = CreateFileW(devicePath, GENERIC_READ | GENERIC_WRITE,
            FILE_SHARE_READ | FILE_SHARE_WRITE, 0, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, 0);
        if (handle.IsInvalid) return null;

        using var stream = new FileStream(handle, FileAccess.ReadWrite, bufferSize: 0, isAsync: true);
        var request = new byte[ReportLength];
        request[0] = CommandId;
        request[1] = CommandBattery;
        request[ReportLength - 1] = (byte)(0x55 - (CommandId + CommandBattery)); // checksum

        using var timeout = new CancellationTokenSource(timeoutMs);
        try
        {
            await stream.WriteAsync(request, timeout.Token);
            var buffer = new byte[64];
            while (true)
            {
                int read = await stream.ReadAsync(buffer, timeout.Token);
                if (read >= 10 && buffer[0] == CommandId && buffer[1] == CommandBattery)
                    return new MouseBatteryStatus(
                        Percent: Math.Clamp((int)buffer[6], 0, 100),
                        Charging: buffer[7] == 0x01,
                        Millivolts: (buffer[8] << 8) | buffer[9]);
            }
        }
        catch (OperationCanceledException) { return null; }
        catch (IOException) { return null; }  // mouse scollegato durante la lettura
    }

    static bool IsCommandInterface(string path)
    {
        using SafeFileHandle handle = CreateFileW(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, 0, OPEN_EXISTING, 0, 0);
        if (handle.IsInvalid || !HidD_GetPreparsedData(handle, out nint preparsed)) return false;
        try
        {
            return HidP_GetCaps(preparsed, out HIDP_CAPS caps) == HIDP_STATUS_SUCCESS
                && caps.UsagePage == VendorUsagePage
                && caps.OutputReportByteLength == ReportLength;
        }
        finally { HidD_FreePreparsedData(preparsed); }
    }

    static unsafe List<string> GetInterfacePaths(Guid classGuid)
    {
        var paths = new List<string>();
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (CM_Get_Device_Interface_List_SizeW(out uint length, ref classGuid, null, CM_GET_DEVICE_INTERFACE_LIST_PRESENT) != CR_SUCCESS || length <= 1)
                return paths;
            var buffer = new char[length];
            uint result;
            fixed (char* p = buffer)
                result = CM_Get_Device_Interface_ListW(ref classGuid, null, p, length, CM_GET_DEVICE_INTERFACE_LIST_PRESENT);
            if (result == CR_BUFFER_SMALL) continue;  // un dispositivo è comparso nel frattempo
            if (result != CR_SUCCESS) return paths;
            paths.AddRange(new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries));
            return paths;
        }
        return paths;
    }

    // ---- Win32 (hid.dll, cfgmgr32.dll, kernel32.dll) ----

    const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
    const uint FILE_SHARE_READ = 0x1, FILE_SHARE_WRITE = 0x2, OPEN_EXISTING = 3, FILE_FLAG_OVERLAPPED = 0x40000000;
    const int HIDP_STATUS_SUCCESS = 0x00110000;
    const uint CR_SUCCESS = 0x0, CR_BUFFER_SMALL = 0x1A, CM_GET_DEVICE_INTERFACE_LIST_PRESENT = 0x0;

    [StructLayout(LayoutKind.Sequential)]
    unsafe struct HIDP_CAPS
    {
        public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
        public fixed ushort Reserved[17];
        public ushort NumberLinkCollectionNodes, NumberInputButtonCaps, NumberInputValueCaps, NumberInputDataIndices,
            NumberOutputButtonCaps, NumberOutputValueCaps, NumberOutputDataIndices,
            NumberFeatureButtonCaps, NumberFeatureValueCaps, NumberFeatureDataIndices;
    }

    [LibraryImport("kernel32.dll", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    private static partial SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode,
        nint securityAttributes, uint creationDisposition, uint flagsAndAttributes, nint templateFile);

    [LibraryImport("hid.dll")]
    private static partial void HidD_GetHidGuid(out Guid hidGuid);

    [LibraryImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool HidD_GetPreparsedData(SafeFileHandle device, out nint preparsedData);

    [LibraryImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool HidD_FreePreparsedData(nint preparsedData);

    [LibraryImport("hid.dll")]
    private static partial int HidP_GetCaps(nint preparsedData, out HIDP_CAPS capabilities);

    [LibraryImport("cfgmgr32.dll")]
    private static unsafe partial uint CM_Get_Device_Interface_List_SizeW(out uint length, ref Guid interfaceClassGuid, char* deviceId, uint flags);

    [LibraryImport("cfgmgr32.dll")]
    private static unsafe partial uint CM_Get_Device_Interface_ListW(ref Guid interfaceClassGuid, char* deviceId, char* buffer, uint length, uint flags);
}
