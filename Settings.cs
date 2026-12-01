using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace CambiaAudio;

/// <summary>Impostazioni salvate in %APPDATA%\CambiaAudio\config.json.</summary>
sealed class AppSettings
{
    static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    /// <summary>Uscite tra cui alterna la scorciatoia. Se vuota, alterna tra tutte quelle attive.</summary>
    public List<string> CycleDeviceIds { get; set; } = new();

    /// <summary>Messaggio per l'utente quando il file era illeggibile ed è stato messo da parte.</summary>
    [JsonIgnore]
    public string? LoadWarning { get; private set; }

    static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CambiaAudio");
    public static string FilePath => Path.Combine(Folder, "config.json");
    public static string BackupPath => FilePath + ".bak";

    public static AppSettings Load()
    {
        if (!File.Exists(FilePath)) return new AppSettings();
        try
        {
            return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath))
                ?? throw new JsonException("file vuoto");
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Non si sovrascrive in silenzio: prima si mette da parte una copia del file illeggibile.
            var defaults = new AppSettings();
            try
            {
                File.Copy(FilePath, BackupPath, overwrite: true);
                defaults.LoadWarning = "Impostazioni illeggibili: copia in config.json.bak, uso quelle predefinite";
            }
            catch (Exception copyError) when (copyError is IOException or UnauthorizedAccessException)
            {
                defaults.LoadWarning = "Impostazioni illeggibili: uso quelle predefinite";
            }
            return defaults;
        }
    }

    /// <summary>Salvataggio atomico: scrive un file temporaneo nella stessa cartella e poi lo sostituisce.</summary>
    public void Save()
    {
        Directory.CreateDirectory(Folder);
        string temp = FilePath + ".tmp";
        using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(stream, this, JsonOptions);
            stream.Flush(flushToDisk: true);
        }
        File.Move(temp, FilePath, overwrite: true);
    }
}

enum AutostartState
{
    Off,
    On,
    /// <summary>Attivo nella chiave Run ma disattivato dall'utente in Gestione attività o Impostazioni.</summary>
    DisabledByUser,
}

/// <summary>
/// Avvio automatico con Windows tramite la chiave Run dell'utente.
/// Rispetta la scelta fatta in Gestione attività: lo stato StartupApproved si legge e non si sovrascrive mai.
/// </summary>
static class Autostart
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    // Valore non documentato scritto da Gestione attività e da Impostazioni > App > Avvio.
    // Osservato: primo byte pari = attivo, dispari = disattivato. Se manca o ha un altro formato, vale "attivo".
    const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    const string ValueName = "CambiaAudio";

    static string Command => $"\"{Environment.ProcessPath}\"";

    public static AutostartState GetState()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey);
        if (run?.GetValue(ValueName) is not string command || command.Length == 0) return AutostartState.Off;

        using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
        return approved?.GetValue(ValueName) is byte[] { Length: > 0 } state && state[0] % 2 == 1
            ? AutostartState.DisabledByUser
            : AutostartState.On;
    }

    public static void Enable()
    {
        using var run = Registry.CurrentUser.CreateSubKey(RunKey);
        run.SetValue(ValueName, Command);
    }

    public static void Disable()
    {
        using var run = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
        run?.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    /// <summary>Apre Impostazioni > App > Avvio, l'unico posto dove l'utente riattiva ciò che ha disattivato.</summary>
    public static void OpenStartupSettings() =>
        Process.Start(new ProcessStartInfo("ms-settings:startupapps") { UseShellExecute = true });
}
