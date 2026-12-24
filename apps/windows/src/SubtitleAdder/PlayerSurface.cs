using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;

namespace SubtitleAdder;

/// <summary>The player area. Can hide the mouse pointer while it is over it.</summary>
public sealed partial class PlayerSurface : Grid
{
    private static readonly Lazy<InputCursor?> BlankCursor = new(CreateBlankCursor);
    private bool _hidesPointer;

    public bool HidesPointer
    {
        get => _hidesPointer;
        set
        {
            if (_hidesPointer == value) return;
            _hidesPointer = value;
            ProtectedCursor = value ? BlankCursor.Value : null;
        }
    }

    /// <summary>
    /// WinUI has no "no pointer" shape, and ShowCursor counts for the whole thread: a pointer whose every pixel is
    /// transparent only applies here. <c>null</c> (the pointer stays visible) when it can't be made.
    /// </summary>
    private static unsafe InputCursor? CreateBlankCursor()
    {
        try
        {
            // 32 × 32, one bit per pixel: the AND mask keeps the screen, the XOR mask changes nothing.
            var and = new byte[128];
            Array.Fill(and, (byte)0xFF);
            var cursor = CreateCursor(0, 0, 0, 32, 32, and, new byte[128]);
            if (cursor == 0) return null;
            // IInputCursorStaticsInterop (Microsoft.UI.Input.InputCursor.Interop.h): IInspectable, then CreateFromHCursor.
            using var factory = WinRT.ActivationFactory.Get("Microsoft.UI.Input.InputCursor", new Guid("ac6f5065-90c4-46ce-beb7-05e138e54117"));
            var self = factory.ThisPtr;
            nint result = 0;
            Marshal.ThrowExceptionForHR((*(delegate* unmanaged[Stdcall]<nint, nint, nint*, int>**)self)[6](self, cursor, &result));
            try
            {
                return InputCursor.FromAbi(result);
            }
            finally
            {
                Marshal.Release(result);
            }
        }
        catch (Exception error) when (error is COMException or InvalidCastException or NotSupportedException)
        {
            Core.DiagnosticLog.Write("Player", $"No blank pointer: 0x{error.HResult:X8}");
            return null;
        }
    }

    [DllImport("user32.dll")]
    private static extern nint CreateCursor(nint instance, int hotSpotX, int hotSpotY, int width, int height, byte[] andMask, byte[] xorMask);
}
