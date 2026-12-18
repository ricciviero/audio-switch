using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace CambiaAudio;

/// <summary>Icona vicino all'orologio, scorciatoie globali e menu.</summary>
sealed class TrayApp : ApplicationContext
{
    const uint MOD_ALT = 0x0001, MOD_CONTROL = 0x0002, MOD_NOREPEAT = 0x4000;
    // Ctrl+Alt+M è la scorciatoia del microfono dell'app NVIDIA, che parte prima: per il muto si usa Ctrl+Alt+N.
    const uint VK_A = 0x41, VK_N = 0x4E;
    const int OutputHotkeyId = 1, MicHotkeyId = 2;
    const string OutputHotkeyText = "Ctrl+Alt+A";
    const string MicHotkeyText = "Ctrl+Alt+N";
    // Ctrl+Alt+1, 2, 3: finestra in uso sul primo, secondo o terzo monitor da sinistra (id 11, 12, 13).
    const uint VK_0 = 0x30;
    const int MoveHotkeyBaseId = 10, MoveHotkeyCount = 3;
    static readonly Color MutedBackground = Color.FromArgb(140, 28, 32);

    readonly AppSettings settings = AppSettings.Load();
    readonly ContextMenuStrip menu = new();
    readonly NotifyIcon tray;
    readonly HotkeyWindow hotkeys = new();
    readonly Osd osd = new();
    readonly Chime outputChime = Chime.OutputChanged();
    readonly Chime micOnChime = Chime.MicOn();
    readonly Chime micOffChime = Chime.MicOff();
    readonly System.Windows.Forms.Timer micWatch = new() { Interval = 2000 };
    readonly DesktopBadge desktopBadge = new();  // microfono e batteria del mouse sul desktop
    readonly System.Windows.Forms.Timer batteryTimer = new() { Interval = 10_000 };
    readonly SynchronizationContext ui;
    MouseBatteryStatus? lastBattery;
    bool batteryReading;
    bool windowMoving;
    bool? micMuted;   // stato mostrato ora nell'icona (null = nessun microfono)
    Icon? trayIcon;
    DateTime lastTooltipUpdate = DateTime.MinValue;

    public TrayApp()
    {
        menu.Opening += (_, _) => BuildMenu();

        tray = new NotifyIcon
        {
            ContextMenuStrip = menu,
            Text = "Cambia audio",
            Visible = true,
        };
        tray.MouseUp += (_, e) => { if (e.Button == MouseButtons.Left) ShowMenu(); };
        tray.MouseMove += (_, _) => UpdateTooltip();
        RefreshMicState(force: true);

        hotkeys.Pressed += id =>
        {
            if (id == OutputHotkeyId) CycleOutput();
            else if (id == MicHotkeyId) ToggleMic();
            else if (id > MoveHotkeyBaseId && id <= MoveHotkeyBaseId + MoveHotkeyCount) _ = MoveWindowAsync(id - MoveHotkeyBaseId);
        };
        var busy = new List<string>();
        if (!hotkeys.Register(OutputHotkeyId, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_A)) busy.Add(OutputHotkeyText);
        if (!hotkeys.Register(MicHotkeyId, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_N)) busy.Add(MicHotkeyText);
        for (int n = 1; n <= MoveHotkeyCount; n++)
            if (!hotkeys.Register(MoveHotkeyBaseId + n, MOD_CONTROL | MOD_ALT | MOD_NOREPEAT, VK_0 + (uint)n)) busy.Add($"Ctrl+Alt+{n}");
        var notices = new List<string>();
        if (busy.Count > 0) notices.Add($"{string.Join(" e ", busy)} già in uso da un altro programma");
        if (settings.LoadWarning != null) notices.Add(settings.LoadWarning);
        if (notices.Count > 0) osd.ShowText(string.Join("\n", notices), 6000);

        // Il muto può cambiare anche da Windows o da altri programmi: l'icona si aggiorna da sola.
        micWatch.Tick += (_, _) => RefreshMicState();
        micWatch.Start();

        // Batteria del mouse: ogni 10 secondi finché non arriva la prima lettura, poi ogni minuto.
        ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        batteryTimer.Tick += async (_, _) => await RefreshBatteryAsync();
        batteryTimer.Start();
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        _ = RefreshBatteryAsync();
    }

    // ---- Batteria del mouse ----

    async Task RefreshBatteryAsync()
    {
        if (batteryReading) return;
        batteryReading = true;
        try
        {
            var (present, status) = await Task.Run(async () =>
            {
                string? device = MouseBattery.FindDevice();
                return device == null
                    ? (false, (MouseBatteryStatus?)null)
                    : (true, await MouseBattery.ReadAsync(device));
            });

            if (!present)
            {
                // Ricevitore scollegato: niente indicatore.
                lastBattery = null;
                desktopBadge.HideMouse();
                batteryTimer.Interval = 30_000;
                return;
            }

            // Se il mouse è in standby non risponde: si tiene l'ultimo valore letto.
            if (status != null) lastBattery = status;
            desktopBadge.ShowMouse(lastBattery);
            batteryTimer.Interval = lastBattery == null ? 10_000 : 60_000;
        }
        catch
        {
            // La batteria non è essenziale: si riprova al prossimo giro.
        }
        finally
        {
            batteryReading = false;
        }
    }

    void OnDisplaySettingsChanged(object? sender, EventArgs e) => ui.Post(_ => desktopBadge.Refresh(), null);

    // ---- Uscita audio ----

    /// <summary>Passa all'uscita successiva tra quelle scelte per la scorciatoia.</summary>
    void CycleOutput()
    {
        try
        {
            var active = AudioDevices.GetActiveOutputs();
            if (active.Count == 0)
            {
                osd.ShowText("Nessuna uscita audio attiva");
                return;
            }

            var cycle = active.Where(d => settings.CycleDeviceIds.Contains(d.Id)).ToList();
            if (cycle.Count == 0) cycle = active;

            string? current = AudioDevices.GetDefaultOutputId();
            int index = cycle.FindIndex(d => d.Id == current);
            SwitchTo(cycle[(index + 1) % cycle.Count]);
        }
        catch (Exception ex)
        {
            osd.ShowText("Errore: " + ex.Message, 4000);
        }
    }

    void SwitchTo(AudioDevice device)
    {
        try
        {
            AudioDevices.SetDefaultOutput(device.Id);
            outputChime.Play(); // suona già sulla nuova uscita
            osd.ShowText(device.ShortName);
            UpdateTooltip(force: true);
        }
        catch (Exception ex)
        {
            osd.ShowText("Errore: " + ex.Message, 4000);
        }
    }

    // ---- Microfono ----

    /// <summary>Mette o toglie il muto al microfono per tutti i programmi.</summary>
    void ToggleMic()
    {
        try
        {
            bool? muted = AudioDevices.ToggleMicMute();
            if (muted == null)
            {
                osd.ShowText("Nessun microfono attivo", 2000, Glyphs.Microphone);
                return;
            }
            (muted.Value ? micOffChime : micOnChime).Play();
            osd.ShowText(muted.Value ? "Microfono disattivato" : "Microfono attivo", 1500, Glyphs.Microphone,
                muted.Value ? MutedBackground : null);
            RefreshMicState(force: true);
        }
        catch (Exception ex)
        {
            osd.ShowText("Errore: " + ex.Message, 4000);
        }
    }

    /// <summary>Aggiorna l'indicatore sul desktop e, se lo stato è cambiato, l'icona (pallino rosso = microfono in muto).</summary>
    void RefreshMicState(bool force = false)
    {
        bool? state;
        try { state = AudioDevices.IsMicMuted(); }
        catch { return; }

        // A ogni giro, così l'indicatore ricompare anche dopo un riavvio di Esplora risorse.
        desktopBadge.ShowMic(state);

        if (!force && state == micMuted && trayIcon != null) return;
        micMuted = state;

        var previous = trayIcon;
        trayIcon = Glyphs.CreateTrayIcon(micMuted == true);
        tray.Icon = trayIcon;
        previous?.Dispose();
        UpdateTooltip(force: true);
    }

    // ---- Finestre e monitor ----

    /// <summary>Sposta la finestra in uso sul monitor indicato, contando da sinistra.</summary>
    async Task MoveWindowAsync(int monitor)
    {
        if (windowMoving) return;
        windowMoving = true;
        try
        {
            // Fuori dal thread dell'interfaccia: lo spostamento aspetta la risposta dell'altro programma.
            string? problem = await Task.Run(() => WindowMover.MoveForegroundTo(monitor)) switch
            {
                MoveResult.NoMonitor => $"Il monitor {monitor} non è collegato",
                MoveResult.Denied => "Windows non permette di spostare questa finestra",
                MoveResult.NotResponding => "Il programma non risponde: finestra non spostata",
                _ => null,
            };
            if (problem != null) osd.ShowText(problem, 2500, Glyphs.Monitor);
        }
        catch (Exception ex)
        {
            osd.ShowText("Errore: " + ex.Message, 4000, Glyphs.Monitor);
        }
        finally
        {
            windowMoving = false;
        }
    }

    // ---- Menu e tooltip ----

    void BuildMenu()
    {
        menu.Items.Clear();

        List<AudioDevice> devices;
        string? current;
        try
        {
            devices = AudioDevices.GetActiveOutputs();
            current = AudioDevices.GetDefaultOutputId();
        }
        catch (Exception ex)
        {
            menu.Items.Add(new ToolStripMenuItem("Errore: " + ex.Message) { Enabled = false });
            AddExit();
            return;
        }

        menu.Items.Add(new ToolStripMenuItem("Uscita audio") { Enabled = false });
        foreach (var device in devices)
        {
            var item = new ToolStripMenuItem(device.Name) { Checked = device.Id == current };
            item.Click += (_, _) => SwitchTo(device);
            menu.Items.Add(item);
        }

        menu.Items.Add(new ToolStripSeparator());

        var mic = new ToolStripMenuItem($"Microfono in muto ({MicHotkeyText})")
        {
            Checked = micMuted == true,
            Enabled = micMuted != null,
        };
        mic.Click += (_, _) => ToggleMic();
        menu.Items.Add(mic);

        menu.Items.Add(new ToolStripSeparator());

        var cycleMenu = new ToolStripMenuItem($"{OutputHotkeyText} alterna tra");
        foreach (var device in devices)
        {
            var item = new ToolStripMenuItem(device.Name)
            {
                CheckOnClick = true,
                Checked = settings.CycleDeviceIds.Contains(device.Id),
            };
            item.CheckedChanged += (_, _) =>
            {
                settings.CycleDeviceIds.Remove(device.Id);
                if (item.Checked) settings.CycleDeviceIds.Add(device.Id);
                SaveSettings();
            };
            cycleMenu.DropDownItems.Add(item);
        }
        // Resta aperto mentre spunti più uscite.
        cycleMenu.DropDown.Closing += (_, e) =>
        {
            if (e.CloseReason == ToolStripDropDownCloseReason.ItemClicked) e.Cancel = true;
        };
        menu.Items.Add(cycleMenu);

        var startState = Autostart.GetState();
        var autostart = new ToolStripMenuItem(startState == AutostartState.DisabledByUser
            ? "Avvia con Windows (disattivato in Gestione attività)"
            : "Avvia con Windows")
        {
            Checked = startState == AutostartState.On,
        };
        autostart.Click += (_, _) =>
        {
            try
            {
                switch (Autostart.GetState())
                {
                    case AutostartState.On:
                        Autostart.Disable();
                        break;
                    case AutostartState.Off:
                        Autostart.Enable();
                        break;
                    case AutostartState.DisabledByUser:
                        // La scelta fatta in Gestione attività non si scavalca: si riattiva da Impostazioni.
                        osd.ShowText("Riattivalo da Impostazioni > App > Avvio", 4000);
                        Autostart.OpenStartupSettings();
                        break;
                }
            }
            catch (Exception ex) { osd.ShowText("Errore: " + ex.Message, 4000); }
        };
        menu.Items.Add(autostart);

        menu.Items.Add(new ToolStripSeparator());
        AddExit();
    }

    void AddExit()
    {
        var exit = new ToolStripMenuItem("Esci");
        exit.Click += (_, _) => ExitThread();
        menu.Items.Add(exit);
    }

    void SaveSettings()
    {
        try { settings.Save(); }
        catch (Exception ex) { osd.ShowText("Impossibile salvare: " + ex.Message, 4000); }
    }

    void ShowMenu()
    {
        // Il clic sinistro apre lo stesso menu del clic destro.
        typeof(NotifyIcon).GetMethod("ShowContextMenu", BindingFlags.Instance | BindingFlags.NonPublic)?.Invoke(tray, null);
    }

    void UpdateTooltip(bool force = false)
    {
        if (!force && (DateTime.Now - lastTooltipUpdate).TotalSeconds < 1) return;
        lastTooltipUpdate = DateTime.Now;
        try
        {
            string? id = AudioDevices.GetDefaultOutputId();
            var device = AudioDevices.GetActiveOutputs().FirstOrDefault(d => d.Id == id);
            string micText = micMuted switch { true => "in muto", false => "attivo", null => "assente" };
            string tip = $"Uscita: {device?.ShortName ?? "nessuna"}\nMicrofono: {micText}\n{OutputHotkeyText} uscita, {MicHotkeyText} microfono";
            tray.Text = tip.Length > 127 ? tip[..127] : tip;
        }
        catch
        {
            // Il tooltip non è essenziale.
        }
    }

    /// <summary>Usato quando il programma sta per chiudersi per un errore fatale: niente icona fantasma.</summary>
    public void RemoveTrayIcon()
    {
        try { tray.Visible = false; }
        catch { /* il processo sta già terminando */ }
    }

    protected override void ExitThreadCore()
    {
        micWatch.Stop();
        micWatch.Dispose();
        batteryTimer.Stop();
        batteryTimer.Dispose();
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
        desktopBadge.Dispose();
        hotkeys.Dispose();
        tray.Visible = false;
        tray.Dispose();
        trayIcon?.Dispose();
        osd.Dispose();
        outputChime.Dispose();
        micOnChime.Dispose();
        micOffChime.Dispose();
        base.ExitThreadCore();
    }
}

/// <summary>Finestra invisibile che riceve le scorciatoie globali.</summary>
sealed class HotkeyWindow : NativeWindow, IDisposable
{
    const int WM_HOTKEY = 0x0312;
    readonly List<int> registered = new();

    /// <summary>Scatta con l'id della scorciatoia premuta.</summary>
    public event Action<int>? Pressed;

    // HWND_MESSAGE: finestra di soli messaggi, mai visibile.
    public HotkeyWindow() => CreateHandle(new CreateParams { Parent = new IntPtr(-3) });

    public bool Register(int id, uint modifiers, uint key)
    {
        if (!RegisterHotKey(Handle, id, modifiers, key)) return false;
        registered.Add(id);
        return true;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY) Pressed?.Invoke((int)m.WParam);
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        foreach (int id in registered) UnregisterHotKey(Handle, id);
        registered.Clear();
        DestroyHandle();
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    static extern bool UnregisterHotKey(IntPtr hWnd, int id);
}
