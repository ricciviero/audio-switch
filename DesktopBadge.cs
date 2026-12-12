using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace CambiaAudio;

/// <summary>
/// Indicatori in basso a destra sul desktop: stato del microfono (rosso e barrato se in muto)
/// e, accanto, la batteria del mouse.
/// Restano sopra lo sfondo ma sotto tutte le finestre, non prendono mai il focus, lasciano passare i clic
/// alle icone del desktop e restano visibili anche con "Mostra desktop".
/// Come fa: è una finestra trasparente (layered) di proprietà del desktop (Progman), tenuta in fondo
/// all'ordine delle finestre; un aggancio su WM_WINDOWPOSCHANGING impedisce che venga portata sopra.
/// </summary>
sealed partial class DesktopBadge : NativeWindow, IDisposable
{
    const int LowThreshold = 20;
    static readonly Color NormalColor = Color.White;
    static readonly Color AlertColor = Color.FromArgb(255, 92, 92);  // batteria bassa o microfono in muto

    bool mouseVisible;
    MouseBatteryStatus? mouseStatus;
    bool? micMuted;  // null = nessun microfono, l'icona non compare
    nint owner;
    string? lastRender;

    /// <summary>Mostra o aggiorna la batteria del mouse; null = valore non ancora letto ("--%").</summary>
    public void ShowMouse(MouseBatteryStatus? value)
    {
        mouseVisible = true;
        mouseStatus = value;
        Update();
    }

    /// <summary>Toglie la batteria del mouse (per esempio quando il ricevitore è scollegato).</summary>
    public void HideMouse()
    {
        mouseVisible = false;
        mouseStatus = null;
        Update();
    }

    /// <summary>Mostra lo stato del microfono: true = in muto, false = attivo, null = nessun microfono.</summary>
    public void ShowMic(bool? muted)
    {
        micMuted = muted;
        Update();
    }

    /// <summary>Ridisegna e riposiziona dopo un cambio di risoluzione, scala o schermi.</summary>
    public void Refresh()
    {
        if (Handle != IntPtr.Zero) Render(force: true);
    }

    void Update()
    {
        if (!mouseVisible && micMuted == null)
        {
            Destroy();
            return;
        }
        if (EnsureWindow()) Render(force: false);
    }

    void Destroy()
    {
        if (Handle != IntPtr.Zero) DestroyHandle();
        lastRender = null;
    }

    bool EnsureWindow()
    {
        nint desktop = FindWindowW("Progman", null);
        if (desktop == 0) return false;  // Esplora risorse non è in esecuzione
        if (Handle != IntPtr.Zero && IsWindow(Handle) && desktop == owner) return true;

        // Esplora risorse riavviato: il vecchio proprietario non esiste più.
        if (Handle != IntPtr.Zero) DestroyHandle();
        owner = desktop;
        lastRender = null;
        CreateHandle(new CreateParams
        {
            Caption = "CambiaAudio - indicatori desktop",
            Style = WS_POPUP,
            ExStyle = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE,
            Parent = owner,  // per una finestra popup è il proprietario, non il genitore
        });
        return Handle != IntPtr.Zero;
    }

    void Render(bool force)
    {
        if (Handle == IntPtr.Zero) return;

        uint dpi = GetDpiForWindow(Handle);
        float scale = dpi == 0 ? 1f : dpi / 96f;
        Rectangle area = Screen.PrimaryScreen?.WorkingArea ?? Rectangle.Empty;
        string percent = mouseStatus is { } s ? $"{s.Percent}%" : "--%";
        bool charging = mouseStatus?.Charging == true;
        bool low = mouseStatus is { } v && v.Percent < LowThreshold;

        string key = $"{micMuted}|{mouseVisible}|{percent}|{charging}|{low}|{scale}|{area}";
        if (!force && key == lastRender)
        {
            KeepAtBottom();
            return;
        }
        lastRender = key;

        // Da sinistra: microfono, poi mouse e percentuale (con il fulmine se è in carica).
        // Gap = spazio prima del pezzo, in pixel a scala 100%.
        var pieces = new List<(string Text, bool Glyph, Color Color, float Gap)>();
        if (micMuted is bool muted)
            pieces.Add((muted ? Glyphs.MicrophoneOff : Glyphs.Microphone, true, muted ? AlertColor : NormalColor, 0));
        if (mouseVisible)
        {
            Color mouseColor = low ? AlertColor : NormalColor;
            pieces.Add((Glyphs.Mouse, true, mouseColor, pieces.Count > 0 ? 14 : 0));
            pieces.Add((percent, false, mouseColor, 5));
            if (charging) pieces.Add((Glyphs.Charging, true, mouseColor, 3));
        }
        if (pieces.Count == 0) return;

        using var glyphFont = new Font(Glyphs.FontName, 15f * scale, GraphicsUnit.Pixel);
        using var textFont = new Font("Segoe UI Semibold", 15f * scale, GraphicsUnit.Pixel);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();

        float pad = 4 * scale, x = pad;
        var xs = new float[pieces.Count];
        using (var probe = new Bitmap(1, 1))
        using (var g = Graphics.FromImage(probe))
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            for (int i = 0; i < pieces.Count; i++)
            {
                x += pieces[i].Gap * scale;
                xs[i] = x;
                x += g.MeasureString(pieces[i].Text, pieces[i].Glyph ? glyphFont : textFont, PointF.Empty, format).Width;
            }
        }

        float contentHeight = Math.Max(glyphFont.GetHeight(), textFont.GetHeight());
        int width = (int)Math.Ceiling(x + pad);
        int height = (int)Math.Ceiling(contentHeight + pad * 2);
        float textY = pad + (contentHeight - textFont.GetHeight()) / 2;
        float glyphY = pad + (contentHeight - glyphFont.GetHeight()) / 2 + 1.5f * scale;

        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.Transparent);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            // shadow = colore unico per l'ombra; null = ogni pezzo con il suo colore.
            void Draw(Color? shadow, float dx, float dy)
            {
                for (int i = 0; i < pieces.Count; i++)
                {
                    var p = pieces[i];
                    using var brush = new SolidBrush(shadow ?? p.Color);
                    g.DrawString(p.Text, p.Glyph ? glyphFont : textFont, brush, xs[i] + dx, (p.Glyph ? glyphY : textY) + dy, format);
                }
            }

            // Ombra morbida per leggere il testo su qualsiasi sfondo.
            foreach (var (dx, dy) in new[] { (-1f, 0f), (1f, 0f), (0f, -1f), (0f, 1f), (1.5f, 1.5f) })
                Draw(Color.FromArgb(70, 0, 0, 0), dx * scale, dy * scale);
            Draw(Color.FromArgb(150, 0, 0, 0), scale, scale);
            Draw(null, 0, 0);
        }

        int margin = (int)Math.Round(12 * scale);
        var position = new POINT { X = area.Right - width - margin, Y = area.Bottom - height - margin };
        Apply(bitmap, position);
        ShowWindow(Handle, SW_SHOWNOACTIVATE);
        KeepAtBottom();
    }

    void Apply(Bitmap bitmap, POINT position)
    {
        nint screenDc = GetDC(0);
        nint memoryDc = CreateCompatibleDC(screenDc);
        nint hBitmap = bitmap.GetHbitmap(Color.FromArgb(0));
        nint previous = SelectObject(memoryDc, hBitmap);
        try
        {
            var size = new SIZE { cx = bitmap.Width, cy = bitmap.Height };
            var source = new POINT();
            var blend = new BLENDFUNCTION { BlendOp = AC_SRC_OVER, SourceConstantAlpha = 255, AlphaFormat = AC_SRC_ALPHA };
            UpdateLayeredWindow(Handle, screenDc, ref position, ref size, memoryDc, ref source, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            SelectObject(memoryDc, previous);
            DeleteObject(hBitmap);
            DeleteDC(memoryDc);
            ReleaseDC(0, screenDc);
        }
    }

    void KeepAtBottom() =>
        SetWindowPos(Handle, HWND_BOTTOM, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);

    protected override unsafe void WndProc(ref Message m)
    {
        if (m.Msg == WM_WINDOWPOSCHANGING)
        {
            // Chiunque provi a portarla sopra (clic, "Mostra desktop", altre app): resta in fondo.
            var pos = (WINDOWPOS*)m.LParam;
            if ((pos->flags & SWP_NOZORDER) == 0) pos->hwndInsertAfter = HWND_BOTTOM;
        }
        base.WndProc(ref m);
        if (m.Msg == WM_DPICHANGED) Render(force: true);
    }

    public void Dispose() => Destroy();

    // ---- Win32 (user32.dll, gdi32.dll) ----

    const int WS_POPUP = unchecked((int)0x80000000);
    const int WS_EX_LAYERED = 0x00080000, WS_EX_TRANSPARENT = 0x00000020, WS_EX_TOOLWINDOW = 0x00000080, WS_EX_NOACTIVATE = 0x08000000;
    const int WM_WINDOWPOSCHANGING = 0x0046, WM_DPICHANGED = 0x02E0;
    const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010;
    const int SW_SHOWNOACTIVATE = 4;
    const nint HWND_BOTTOM = 1;
    const uint ULW_ALPHA = 0x2;
    const byte AC_SRC_OVER = 0x0, AC_SRC_ALPHA = 0x1;

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)] struct WINDOWPOS { public nint hwnd, hwndInsertAfter; public int x, y, cx, cy; public uint flags; }

    [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial nint FindWindowW(string className, string? windowName);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint hWnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint hWnd, int command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool UpdateLayeredWindow(nint hWnd, nint hdcDst, ref POINT pptDst, ref SIZE psize,
        nint hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint flags);

    [LibraryImport("user32.dll")]
    private static partial nint GetDC(nint hWnd);

    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(nint hWnd, nint hdc);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateCompatibleDC(nint hdc);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(nint hdc);

    [LibraryImport("gdi32.dll")]
    private static partial nint SelectObject(nint hdc, nint obj);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint obj);
}
