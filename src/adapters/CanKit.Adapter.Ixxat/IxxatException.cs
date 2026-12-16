using CanKit.Core.Exceptions;

namespace CanKit.Adapter.Ixxat;

public sealed class IxxatException : CanNativeCallException
{
    internal IxxatException(string operation, uint status)
        : base(operation, $"Ixxat VCI returned 0x{status:X8}.", status) { }

    internal IxxatException(string library, Exception cause)
        : base("Open", NativeLibraryLoad.FormatMessage(library, "HMS Ixxat VCI V4 Windows driver", cause),
            CanKitErrorCode.NativeLibraryNotFound, null, cause)
    { }
}
