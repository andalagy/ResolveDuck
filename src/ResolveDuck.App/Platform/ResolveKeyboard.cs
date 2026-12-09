using System.Runtime.InteropServices;
using ResolveDuck.App.Resolve;
using ResolveDuck.Core;

namespace ResolveDuck.App.Platform;

internal sealed class ResolveKeyboard(Action<TransportKey, nint> observed)
{
    internal const int InputMessage = 0x00FF;
    private const uint Remove = 1;
    private const uint InputSink = 0x100;
    private const uint Keyboard = 1;
    private readonly ScreenCapture _focus = new();
    private readonly HashSet<TransportKey> _pressed = [];

    internal bool Register(nint window) => RegisterRawInputDevices(
        [new RawInputDevice(1, 6, InputSink, window)], 1, (uint)Marshal.SizeOf<RawInputDevice>());

    internal void Unregister() => RegisterRawInputDevices(
        [new RawInputDevice(1, 6, Remove, 0)], 1, (uint)Marshal.SizeOf<RawInputDevice>());

    internal void Observe(nint input)
    {
        var size = (uint)Marshal.SizeOf<KeyboardInput>();
        var copied = GetRawInputData(input, 0x10000003, out var data, ref size,
            (uint)Marshal.SizeOf<InputHeader>());
        if (copied < 40 || copied > 48 || data.Header.Type != Keyboard)
        {
            return;
        }

        TransportKey? key = data.VirtualKey switch
        {
            0x20 => TransportKey.Space,
            0x4a => TransportKey.J,
            0x4b => TransportKey.K,
            0x4c => TransportKey.L,
            _ => null
        };
        if (key is not { } transportKey)
        {
            return;
        }

        if ((data.Flags & 1) != 0)
        {
            _pressed.Remove(transportKey);
            return;
        }

        if (_pressed.Add(transportKey) && !Down(0x10) && !Down(0x11) && !Down(0x12) &&
            !Down(0x5b) && !Down(0x5c) && _focus.ForegroundResolve() is { } target)
        {
            observed(transportKey, target.Handle);
        }
    }

    private static bool Down(int key) => GetAsyncKeyState(key) < 0;

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct RawInputDevice(ushort Page, ushort Usage, uint Flags, nint Window);

    [StructLayout(LayoutKind.Sequential)]
    private struct InputHeader
    {
        public uint Type;
        public uint Size;
        public nint Device;
        public nint WParam;
    }

    // RAWINPUT can include padding for the larger RAWMOUSE union member on 64-bit Windows.
    [StructLayout(LayoutKind.Sequential, Size = 48)]
    private struct KeyboardInput
    {
        public InputHeader Header;
        public ushort MakeCode;
        public ushort Flags;
        public ushort Reserved;
        public ushort VirtualKey;
        public uint Message;
        public uint ExtraInformation;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterRawInputDevices(RawInputDevice[] devices, uint count, uint size);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(nint input, uint command, out KeyboardInput data,
        ref uint size, uint headerSize);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);
}
