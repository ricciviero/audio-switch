namespace CambiaAudio;

/// <summary>Registro degli errori imprevisti in %LOCALAPPDATA%\CambiaAudio\errori.log (massimo circa 512 KB).</summary>
static class ErrorLog
{
    const long MaxBytes = 512 * 1024;

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CambiaAudio", "errori.log");

    public static void Write(string context, Exception? error)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var file = new FileInfo(FilePath);
            if (file.Exists && file.Length > MaxBytes) file.Delete();
            File.AppendAllText(FilePath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {context}: {error}{Environment.NewLine}");
        }
        catch
        {
            // Il registro non deve mai causare a sua volta un errore.
        }
    }
}
