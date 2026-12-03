using System;
using CanKit.Core.Exceptions;

namespace CanKit.Adapter.Candlelight;

public sealed class CandlelightCanException : CanNativeCallException
{
    private CandlelightCanException(string operation, string message, Exception innerException)
        : base(operation, message, CanKitErrorCode.NativeLibraryNotFound, nativeErrorCode: null, innerException)
    {
    }

    public static CandlelightCanException NativeLibraryNotFound(string operation, Exception innerException)
        => new(operation, NativeLibraryLoad.FormatMessage("Candle.dll", "Candlelight USB-CAN driver", innerException), innerException);
}
