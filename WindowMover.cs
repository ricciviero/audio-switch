using System.Runtime.InteropServices;

namespace CambiaAudio;

enum MoveResult { Moved, AlreadyThere, NoWindow, NoMonitor, Denied, NotResponding }

/// <summary>
/// Sposta la finestra in uso su un altro monitor. I monitor si contano da sinistra a destra (1, 2, 3...),
/// secondo la disposizione impostata in Windows, riletta a ogni spostamento.
/// La finestra mantiene posizione e dimensioni in proporzione; massimizzata o a schermo intero, resta tale.
/// </summary>
static partial class WindowMover
{
    /// <param name="number">Numero del monitor da sinistra, a partire da 1.</param>
    public static MoveResult MoveForegroundTo(int number)
    {
        nint window = GetForegroundWindow();
        if (window == 0 || IsIconic(window) || IsShellWindow(window)) return MoveResult.NoWindow;

        var screens = Screen.AllScreens.OrderBy(s => s.Bounds.Left).ThenBy(s => s.Bounds.Top).ToArray();
        if (number < 1 || number > screens.Length) return MoveResult.NoMonitor;

        Screen target = screens[number - 1];
        if (Screen.FromHandle(window).DeviceName == target.DeviceName) return MoveResult.AlreadyThere;
        // Un programma bloccato non risponderebbe allo spostamento e terrebbe in attesa anche noi.
        if (IsHungAppWindow(window)) return MoveResult.NotResponding;

        // Una finestra massimizzata va ripristinata, spostata e rimassimizzata: così, quando la si
        // ripristina, torna normale sul monitor nuovo e non su quello vecchio.
        bool maximized = IsZoomed(window);
        if (maximized) ShowWindow(window, SW_RESTORE);

        bool moved = Place(window, target);
        if (maximized) ShowWindow(window, SW_MAXIMIZE);
        return moved ? MoveResult.Moved : MoveResult.Denied;
    }

    static bool Place(nint window, Screen target)
    {
        if (!GetWindowRect(window, out RECT r)) return false;
        Rectangle rect = r.ToRectangle();
        Screen source = Screen.FromHandle(window);

        // Schermo intero senza bordi (giochi, video): copre tutto il monitor, barra delle applicazioni compresa.
        bool fullScreen = rect == source.Bounds;
        bool resizable = fullScreen || (GetWindowLongPtrW(window, GWL_STYLE) & WS_THICKFRAME) != 0;
        Rectangle from = fullScreen ? source.Bounds : source.WorkingArea;
        Rectangle to = fullScreen ? target.Bounds : target.WorkingArea;

        // Due passaggi: se il monitor nuovo ha una scala diversa, dopo il primo il programma si
        // ridimensiona da solo; il secondo riporta la finestra esattamente dove deve stare.
        for (int pass = 0; pass < 2; pass++)
        {
            Rectangle wanted;
            if (resizable)
            {
                wanted = Scale(rect, from, to);
            }
            else
            {
                // Dimensione fissa: si sposta soltanto, con la dimensione che ha in questo momento.
                if (!GetWindowRect(window, out RECT now)) return false;
                wanted = Fit(Scale(rect, from, to).Location, now.ToRectangle().Size, to);
            }

            uint flags = SWP_NOZORDER | SWP_NOOWNERZORDER | SWP_NOACTIVATE | (resizable ? 0 : SWP_NOSIZE);
            if (!SetWindowPos(window, 0, wanted.X, wanted.Y, wanted.Width, wanted.Height, flags)) return false;
        }
        return true;
    }

    /// <summary>Stesso posto e stesse proporzioni, da un'area all'altra.</summary>
    static Rectangle Scale(Rectangle rect, Rectangle from, Rectangle to)
    {
        double sx = (double)to.Width / from.Width, sy = (double)to.Height / from.Height;
        return Rectangle.FromLTRB(
            to.Left + (int)Math.Round((rect.Left - from.Left) * sx),
            to.Top + (int)Math.Round((rect.Top - from.Top) * sy),
            to.Left + (int)Math.Round((rect.Right - from.Left) * sx),
            to.Top + (int)Math.Round((rect.Bottom - from.Top) * sy));
    }

    /// <summary>Tiene dentro l'area una finestra a dimensione fissa, con la barra del titolo sempre raggiungibile.</summary>
    static Rectangle Fit(Point position, Size size, Rectangle area) => new(
        Math.Max(area.Left, Math.Min(position.X, area.Right - size.Width)),
        Math.Max(area.Top, Math.Min(position.Y, area.Bottom - size.Height)),
        size.Width, size.Height);

    /// <summary>Desktop e barra delle applicazioni non si spostano.</summary>
    static unsafe bool IsShellWindow(nint window)
    {
        if (window == GetShellWindow()) return true;
        char* buffer = stackalloc char[64];
        int length = GetClassNameW(window, buffer, 64);
        return new string(buffer, 0, length) is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";
    }

    // ---- Win32 (user32.dll) ----

    const int SW_MAXIMIZE = 3, SW_RESTORE = 9;
    const int GWL_STYLE = -16;
    const nint WS_THICKFRAME = 0x00040000;
    const uint SWP_NOSIZE = 0x0001, SWP_NOZORDER = 0x0004, SWP_NOACTIVATE = 0x0010, SWP_NOOWNERZORDER = 0x0200;

    [StructLayout(LayoutKind.Sequential)]
    struct RECT
    {
        public int Left, Top, Right, Bottom;
        public readonly Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    [LibraryImport("user32.dll")]
    private static partial nint GetForegroundWindow();

    [LibraryImport("user32.dll")]
    private static partial nint GetShellWindow();

    [LibraryImport("user32.dll")]
    private static unsafe partial int GetClassNameW(nint hWnd, char* className, int maxCount);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsIconic(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsZoomed(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool IsHungAppWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint hWnd, out RECT rect);

    [LibraryImport("user32.dll")]
    private static partial nint GetWindowLongPtrW(nint hWnd, int index);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool ShowWindow(nint hWnd, int command);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool SetWindowPos(nint hWnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);
}
