using Microsoft.Win32.SafeHandles;

namespace RpHand.Native;

/// <summary>
/// Deterministic SafeHandle wrapping opaque native <c>rphand_hand_t*</c> and calling <c>rphand_destroy</c>.
/// </summary>
public sealed class SafeHandHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SafeHandHandle() : base(ownsHandle: true)
    {
    }

    public SafeHandHandle(nint existingHandle, bool ownsHandle = true) : base(ownsHandle)
    {
        SetHandle(existingHandle);
    }

    public static SafeHandHandle Create()
    {
        nint ptr = NativeMethods.rphand_create();
        if (ptr == nint.Zero)
            throw new InvalidOperationException("Native rphand_create() returned null.");
        return new SafeHandHandle(ptr, ownsHandle: true);
    }

    protected override bool ReleaseHandle()
    {
        if (handle != nint.Zero)
        {
            NativeMethods.rphand_destroy(handle);
            handle = nint.Zero;
        }
        return true;
    }
}
