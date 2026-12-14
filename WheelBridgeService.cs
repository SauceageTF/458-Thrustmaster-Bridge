using LibUsbDotNet;
using LibUsbDotNet.LibUsb;
using LibUsbDotNet.Main;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Exceptions;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.Xbox360;

namespace WheelBridge;

/// <summary>
/// Snapshot of the wheel's current state, safe to read from any thread.
/// <see cref="Wheel"/>/<see cref="Throttle"/>/<see cref="Brake"/> are what the game
/// sees; the *Input values are the physical positions before deadzone/curve
/// (see <see cref="AxisShaping"/>), and the Raw* values are straight off USB.
/// </summary>
public sealed record WheelState(
    bool WheelConnected,
    bool VigemConnected,
    double Wheel,
    double Throttle,
    double Brake,
    bool A, bool B, bool X, bool Y,
    bool LeftShoulder, bool RightShoulder,
    bool Start, bool Back,
    bool Up, bool Down, bool Left, bool Right,
    string? StatusMessage)
{
    public double WheelInput { get; init; }
    public double ThrottleInput { get; init; }
    public double BrakeInput { get; init; }

    /// <summary>Set once the first Input frame arrives, so the calibration wizard doesn't sample placeholder zeros.</summary>
    public bool HasInput { get; init; }
    public int RawWheel { get; init; }
    public int RawThrottle { get; init; }
    public int RawBrake { get; init; }

    /// <summary>The profile's shift button is held (always false without a shift layer).</summary>
    public bool ShiftHeld { get; init; }

    /// <summary>The wheel is plugged in but Windows gave it a driver other than WinUSB (see <see cref="WheelDriver"/>).</summary>
    public bool DriverNeedsSetup { get; init; }

    /// <summary>The ViGEmBus driver isn't installed, so there's no virtual controller (see <see cref="VigemBusInstaller"/>).</summary>
    public bool VigemMissing { get; init; }

    public static readonly WheelState Initial = new(
        false, false, 0, 0, 0,
        false, false, false, false,
        false, false,
        false, false,
        false, false, false, false,
        "Starting...");
}

/// <summary>
/// Reads raw USB reports from the Thrustmaster Ferrari 458 Spider (VID 0x044F,
/// PID 0xB671) -- bound to WinUSB via Zadig, since Windows' own Xbox accessory
/// driver claims the device but never finishes initializing it for
/// Windows.Gaming.Input/XInput/GIP -- and republishes them as a virtual Xbox 360
/// controller via ViGEmBus. See README.md for the reverse-engineered report format.
/// </summary>
public sealed class WheelBridgeService : IDisposable
{
    private const int VendorId = 0x044F;
    private const int ProductId = 0xB671;

    // GIP (Gaming Input Protocol) frame command IDs. This device is a real GIP
    // accessory (declares the MS_COMP_XGIP10 compatible ID) -- it doesn't just
    // free-stream input reports, it sends an Announce and then waits for the
    // host to complete a small handshake before it starts sending Input frames.
    private const byte GipCmdAnnounce = 0x02;
    private const byte GipCmdPowerMode = 0x05;
    private const byte GipCmdLedMode = 0x0A;
    private const byte GipCmdSerialNumber = 0x1E;
    private const byte GipCmdInput = 0x20;
    private const byte GipTypeRequest = 0x02;
    private const byte GipTypeRequestAck = 0x03;

    // Offsets into a Cmd_Input frame (4-byte GIP header + payload).
    private const int WheelOffset = 6;
    private const int ThrottleOffset = 8;
    private const int BrakeOffset = 10;
    // Button bits are in ButtonMapping.InputBits.

    private readonly object _lock = new();
    private WheelState _state = WheelState.Initial;
    private CancellationTokenSource? _cts;
    private Thread? _thread;

    private volatile WheelSettings _settings = new();

    /// <summary>Read on every packet from the bridge thread; assign a whole new instance to update (no partial-write races).</summary>
    public WheelSettings Settings
    {
        get => _settings;
        set
        {
            _settings = value;
            Haptics.Settings = value;
        }
    }

    /// <summary>Rumble the game sends to the virtual pad, forwarded to an external motor since the wheel has none.</summary>
    public HapticOutput Haptics { get; } = new();

    public event Action<WheelState>? StateChanged;

    /// <summary>
    /// A wheel button mapped to an app action (<see cref="ButtonMapping.AppActions"/>)
    /// was pressed. Raised once per press, on the bridge thread. Recentering is done
    /// before this fires; the rest is up to the handler.
    /// </summary>
    public event Action<PadButton>? AppActionTriggered;

    public WheelState CurrentState
    {
        get { lock (_lock) return _state; }
    }

    public void Start()
    {
        if (_thread is not null)
            return;

        _cts = new CancellationTokenSource();
        _thread = new Thread(() => Run(_cts.Token)) { IsBackground = true, Name = "WheelBridge" };
        _thread.Start();
        Haptics.Start();
    }

    public void Stop()
    {
        _cts?.Cancel();
        _thread?.Join(TimeSpan.FromSeconds(2));
        _thread = null;
        Haptics.Stop();
    }

    public void Dispose() => Stop();

    private void SetState(WheelState state)
    {
        lock (_lock) _state = state;
        StateChanged?.Invoke(state);
    }

    /// <summary>
    /// Completes the GIP handshake (power on, LED, serial number request) that this
    /// device requires before it will start sending Input frames. Modeled on the
    /// verified-working handshake in medusalix/xow (controller/controller.cpp).
    /// </summary>
    private static void SendGipHandshake(UsbEndpointWriter writer, byte deviceId)
    {
        byte seq = 1;
        byte TypeByte(byte type) => (byte)(((type & 0x0F) << 4) | (deviceId & 0x0F));

        writer.Write(new byte[] { GipCmdPowerMode, TypeByte(GipTypeRequest), seq++, 0x01, 0x00 }, 500, out _);
        writer.Write(new byte[] { GipCmdLedMode, TypeByte(GipTypeRequest), seq++, 0x03, 0x00, 0x01, 0x14 }, 500, out _);
        writer.Write(new byte[] { GipCmdSerialNumber, TypeByte(GipTypeRequestAck), seq++, 0x01, 0x04 }, 500, out _);
    }

    /// <summary>
    /// Works out which XInput slot the virtual pad landed in. ViGEmBus can report it
    /// directly on recent drivers; otherwise fall back to "whichever slot appeared
    /// after Connect", giving XInput a moment to notice the new device.
    /// </summary>
    private static int ResolveVirtualPadSlot(IXbox360Controller pad, HashSet<int> slotsBefore)
    {
        try
        {
            return pad.UserIndex;
        }
        catch (Exception)
        {
            // Older ViGEmBus, or the index isn't assigned yet -- diff instead.
        }

        for (var attempt = 0; attempt < 10; attempt++)
        {
            var added = XInputRumble.ConnectedSlots().Where(s => !slotsBefore.Contains(s)).ToList();
            if (added.Count == 1)
                return added[0];
            Thread.Sleep(100);
        }
        return HapticOutput.VirtualPadSlotUnknown;
    }

    /// <summary>
    /// The wheel isn't usable yet. If that's because it's on the wrong driver, say
    /// so (the UI offers the one-time setup); otherwise show <paramref name="message"/>.
    /// </summary>
    private void ReportWheelNotOpen(string message)
    {
        var (driver, service) = WheelDriver.Check();
        var needsSetup = driver == WheelDriverStatus.NeedsSetup;
        if (needsSetup)
        {
            message = service is null
                ? "Wheel found, but Windows hasn't given it a driver. It needs the one-time setup."
                : $"Wheel found, but Windows gave it the \"{service}\" driver, which never starts it. It needs the one-time setup.";
        }
        SetState(CurrentState with { WheelConnected = false, DriverNeedsSetup = needsSetup, StatusMessage = message });
    }

    private void Run(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            UsbContext? context = null;
            IDisposable? deviceCollection = null;
            IUsbDevice? device = null;
            ViGEmClient? client = null;

            try
            {
                context = new UsbContext();
                // Keep the whole enumerated collection alive (and dispose it, below) for as
                // long as we hold any device from it -- libusb refcounts every enumerated
                // device (not just the one we pick), and disposing the context while other
                // entries are still only GC-finalized (not explicitly released) corrupts
                // native state (AccessViolationException from LibUsbDotNet.NativeMethods.UnrefDevice).
                var collection = context.List();
                deviceCollection = collection;
                var found = collection.FirstOrDefault(d => d.VendorId == VendorId && d.ProductId == ProductId);
                if (found is null)
                {
                    ReportWheelNotOpen("Waiting for wheel...");
                    Thread.Sleep(1000);
                    continue;
                }

                device = found;
                if (!device.TryOpen())
                {
                    ReportWheelNotOpen("Found wheel but failed to open it, retrying...");
                    Thread.Sleep(2000);
                    continue;
                }

                device.ClaimInterface(device.Configs[0].Interfaces[0].Number);
                var reader = device.OpenEndpointReader(ReadEndpointID.Ep01, 64, EndpointType.Interrupt);
                var writer = device.OpenEndpointWriter(WriteEndpointID.Ep01, EndpointType.Interrupt);

                // The device announces itself (GIP Announce frame) as soon as the interface
                // is claimed, then sits idle until the handshake below is sent -- it will
                // never send real Input frames on its own.
                var announceBuf = new byte[64];
                if (reader.Read(announceBuf, 1000, out int announceBytes) == Error.Success &&
                    announceBytes >= 4 && announceBuf[0] == GipCmdAnnounce)
                {
                    byte deviceId = (byte)(announceBuf[1] & 0x0F);
                    SendGipHandshake(writer, deviceId);
                }

                try
                {
                    client = new ViGEmClient();
                }
                catch (VigemBusNotFoundException)
                {
                    SetState(CurrentState with { VigemConnected = false, VigemMissing = true, StatusMessage = "ViGEmBus isn't installed, so there's no virtual controller yet." });
                    Thread.Sleep(2000);
                    continue;
                }

                var pad = client.CreateXbox360Controller();
                // Send each frame as one report, so the game never sees a half-updated
                // state (e.g. a remapped press moving from one button to another).
                pad.AutoSubmitReport = false;
                // Games rumble the virtual pad like any Xbox 360 controller; the
                // wheel can't act on it, so hand it to the external motor driver.
                pad.FeedbackReceived += (_, fb) => Haptics.SetRumble(fb.LargeMotor, fb.SmallMotor);
                var slotsBefore = XInputRumble.ConnectedSlots().ToHashSet();
                pad.Connect();
                Haptics.VirtualPadSlot = ResolveVirtualPadSlot(pad, slotsBefore);
                SetState(CurrentState with { WheelConnected = true, VigemConnected = true, StatusMessage = "Connected" });

                var buf = new byte[64];
                var down = new bool[ButtonMapping.WheelButtonCount];
                var padButtons = new bool[ButtonMapping.PadButtonCount];
                var layers = new ButtonLayerResolver();
                var actionHeld = new bool[ButtonMapping.PadButtonCount];
                while (!token.IsCancellationRequested)
                {
                    var err = reader.Read(buf, 500, out int bytesRead);
                    if (err == Error.NoDevice)
                    {
                        SetState(CurrentState with { WheelConnected = false, StatusMessage = "Wheel disconnected, waiting for reconnect..." });
                        break;
                    }
                    // Timeouts, short reads, and non-Input GIP frames (e.g. a repeated
                    // Announce) are all just skipped -- only Input frames carry live state.
                    if (err != Error.Success || bytesRead < 12 || buf[0] != GipCmdInput)
                        continue;

                    var settings = Settings;
                    var tuning = settings.Active;

                    var wheelRaw = BitConverter.ToUInt16(buf, WheelOffset);
                    var throttleRaw = BitConverter.ToUInt16(buf, ThrottleOffset);
                    var brakeRaw = BitConverter.ToUInt16(buf, BrakeOffset);

                    var wheelInput = AxisShaping.NormalizeSteering(wheelRaw, settings);
                    var throttleInput = AxisShaping.NormalizePedal(throttleRaw, settings.ThrottleRestRaw, settings.ThrottleMaxRaw);
                    var brakeInput = AxisShaping.NormalizePedal(brakeRaw, settings.BrakeRestRaw, settings.BrakeMaxRaw);

                    var wheel = AxisShaping.ShapeSteering(wheelInput, tuning);
                    if (tuning.InvertSteering)
                        wheel = -wheel;
                    var throttle = AxisShaping.ShapePedal(throttleInput, tuning.ThrottleDeadzone, tuning.ThrottleCurve);
                    var brake = AxisShaping.ShapePedal(brakeInput, tuning.BrakeDeadzone, tuning.BrakeCurve);

                    pad.SetAxisValue(Xbox360Axis.LeftThumbX, (short)Math.Clamp(wheel * short.MaxValue, short.MinValue, short.MaxValue));
                    pad.SetSliderValue(Xbox360Slider.RightTrigger, (byte)(throttle * 255));
                    pad.SetSliderValue(Xbox360Slider.LeftTrigger, (byte)(brake * 255));

                    // Physical buttons -> the profile's mapping and shift layer -> pad buttons.
                    ButtonMapping.ReadPressed(buf, down);
                    var shiftHeld = layers.Resolve(down, tuning, padButtons);
                    foreach (var (padButton, xboxButton) in ButtonMapping.XboxButtons)
                        pad.SetButtonState(xboxButton, padButtons[(int)padButton]);
                    pad.SubmitReport();

                    // App actions fire on the press, not while held.
                    foreach (var action in ButtonMapping.AppActions)
                    {
                        var held = padButtons[(int)action];
                        if (held && !actionHeld[(int)action])
                        {
                            // Bungee wheels drift: wherever the wheel rests now becomes center.
                            if (action == PadButton.RecenterSteering)
                                settings.SteeringCenterRaw = wheelRaw;
                            AppActionTriggered?.Invoke(action);
                        }
                        actionHeld[(int)action] = held;
                    }

                    // The STATUS tab shows the physical buttons, so you can see what you're pressing while remapping.
                    bool Down(WheelButton b) => down[(int)b];
                    SetState(new WheelState(
                        true, true, wheel, throttle, brake,
                        A: Down(WheelButton.A), B: Down(WheelButton.B), X: Down(WheelButton.X), Y: Down(WheelButton.Y),
                        LeftShoulder: Down(WheelButton.LeftPaddle), RightShoulder: Down(WheelButton.RightPaddle),
                        Start: Down(WheelButton.Start), Back: Down(WheelButton.Back),
                        Up: Down(WheelButton.Up), Down: Down(WheelButton.Down), Left: Down(WheelButton.Left), Right: Down(WheelButton.Right),
                        StatusMessage: "Connected")
                    {
                        ShiftHeld = shiftHeld,
                        WheelInput = wheelInput,
                        ThrottleInput = throttleInput,
                        BrakeInput = brakeInput,
                        HasInput = true,
                        RawWheel = wheelRaw,
                        RawThrottle = throttleRaw,
                        RawBrake = brakeRaw,
                    });
                }
            }
            catch (Exception ex)
            {
                // libusb can throw rather than fail cleanly when the wheel is on the wrong driver.
                SetState(CurrentState with { VigemConnected = false });
                ReportWheelNotOpen($"Error: {ex.Message}, retrying...");
                Thread.Sleep(2000);
            }
            finally
            {
                // The pad is going away, so no more feedback events will arrive to clear a held rumble.
                Haptics.SetRumble(0, 0);
                Haptics.VirtualPadSlot = HapticOutput.NoVirtualPad;
                client?.Dispose();
                device?.Close();
                deviceCollection?.Dispose();
                context?.Dispose();
            }
        }
    }
}
