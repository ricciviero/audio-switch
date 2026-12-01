using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;

namespace CambiaAudio;

/// <summary>
/// Indicatore della batteria del mouse in basso a destra sul desktop.
/// Resta sopra lo sfondo ma sotto tutte le finestre, non prende mai il focus, lascia passare i clic
/// alle icone del desktop e resta visibile anche con "Mostra desktop".
/// Come fa: è una finestra trasparente (layered) di proprietà del desktop (Progman), tenuta in fondo
/// all'ordine delle finestre; un aggancio su WM_WINDOWPOSCHANGING impedisce che venga portata sopra.
/// </summary>
sealed partial class DesktopBadge : NativeWindow, IDisposable
{
    const int LowThreshold = 20;
    static readonly Color NormalColor = Color.White;
    static readonly Color LowColor = Color.FromArgb(255, 92, 92);

    MouseBatteryStatus? status;
    nint owner;
    string? lastRender;

    /// <summary>Mostra o aggiorna l'indicatore; null = valore non ancora letto ("--%").</summary>
    public void ShowStatus(MouseBatteryStatus? value)
    {
        status = value;
        if (!EnsureWindow()) return;
        Render(force: false);
    }

    /// <summary>Nasconde l'indicatore (per esempio quando il ricevitore del mouse è scollegato).</summary>
    public void HideBadge()
    {
        if (Handle != IntPtr.Zero) DestroyHandle();
        lastRender = null;
    }

    /// <summary>Ridisegna e riposiziona dopo un cambio di risoluzione, scala o schermi.</summary>
    public void Refresh()
    {
        if (Handle != IntPtr.Zero) Render(force: true);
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
            Caption = "CambiaAudio - batteria mouse",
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
        string percent = status is { } s ? $"{s.Percent}%" : "--%";
        bool charging = status?.Charging == true;
        bool low = status is { } v && v.Percent < LowThreshold;

        string key = $"{percent}|{charging}|{low}|{scale}|{area}";
        if (!force && key == lastRender)
        {
            KeepAtBottom();
            return;
        }
        lastRender = key;

        using var glyphFont = new Font(Glyphs.FontName, 15f * scale, GraphicsUnit.Pixel);
        using var textFont = new Font("Segoe UI Semibold", 15f * scale, GraphicsUnit.Pixel);
        using var format = (StringFormat)StringFormat.GenericTypographic.Clone();

        SizeF glyphSize, textSize, boltSize;
        using (var probe = new Bitmap(1, 1))
        using (var g = Graphics.FromImage(probe))
        {
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            glyphSize = g.MeasureString(Glyphs.Mouse, glyphFont, PointF.Empty, format);
            textSize = g.MeasureString(percent, textFont, PointF.Empty, format);
            boltSize = g.MeasureString(Glyphs.Charging, glyphFont, PointF.Empty, format);
        }

        float pad = 4 * scale, gap = 5 * scale;
        float contentHeight = Math.Max(glyphFont.GetHeight(), textFont.GetHeight());
        float contentWidth = glyphSize.Width + gap + textSize.Width + (charging ? gap * 0.6f + boltSize.Width : 0);
        int width = (int)Math.Ceiling(contentWidth + pad * 2);
        int height = (int)Math.Ceiling(contentHeight + pad * 2);
        float textY = pad + (contentHeight - textFont.GetHeight()) / 2;
        float glyphY = pad + (contentHeight - glyphFont.GetHeight()) / 2 + 1.5f * scale;

        using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bitmap))
        {
            g.Clear(Color.Transparent);
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;

            void Draw(Brush brush, float dx, float dy)
            {
                float x = pad + dx;
                g.DrawString(Glyphs.Mouse, glyphFont, brush, x, glyphY + dy, format);
                x += glyphSize.Width + gap;
                g.DrawString(percent, textFont, brush, x, textY + dy, format);
                if (charging)
                    g.DrawString(Glyphs.Charging, glyphFont, brush, x + textSize.Width + gap * 0.6f, glyphY + dy, format);
            }

            // Ombra morbida per leggere il testo su qualsiasi sfondo.
            using (var soft = new SolidBrush(Color.FromArgb(70, 0, 0, 0)))
                foreach (var (dx, dy) in new[] { (-1f, 0f), (1f, 0f), (0f, -1f), (0f, 1f), (1.5f, 1.5f) })
                    Draw(soft, dx * scale, dy * scale);
            using (var shadow = new SolidBrush(Color.FromArgb(150, 0, 0, 0)))
                Draw(shadow, scale, scale);
            using (var main = new SolidBrush(low ? LowColor : NormalColor))
                Draw(main, 0, 0);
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

    public void Dispose() => HideBadge();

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
