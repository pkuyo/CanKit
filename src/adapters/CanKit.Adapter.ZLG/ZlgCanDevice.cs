using CanKit.Abstractions.API.Can;
using CanKit.Abstractions.API.Common;
using System;
using System.Collections.Generic;
using CanKit.Adapter.ZLG.Definitions;
using CanKit.Adapter.ZLG.Diagnostics;
using CanKit.Adapter.ZLG.Exceptions;
using CanKit.Adapter.ZLG.Native;
using CanKit.Adapter.ZLG.Options;
using CanKit.Core.Exceptions;

namespace CanKit.Adapter.ZLG
{
    public sealed class ZlgCanDevice : ICanDevice<ZlgDeviceRTOptionsConfigurator>
    {

        private bool _isDisposed;

        private readonly ZlgDeviceHandle _nativeHandler = new();

        private readonly IDeviceOptions _options;

        // A ZLG channel serves one bus at a time: a second open would re-run ZCAN_InitCAN on it,
        // overwrite the first bus's settings, and both receive loops would read the same queue.
        private static readonly HashSet<(uint Type, uint Index, int Channel)> OpenChannels = new();
        private readonly uint _rawDeviceType;
        private readonly uint _deviceIndex;

        internal void AcquireChannel(int channel)
        {
            lock (OpenChannels)
            {
                if (!OpenChannels.Add((_rawDeviceType, _deviceIndex, channel)))
                    throw new CanBusCreationException($"ZLG channel {channel} is already open or still stopping.");
            }
        }

        internal void ReleaseChannel(int channel)
        {
            lock (OpenChannels) OpenChannels.Remove((_rawDeviceType, _deviceIndex, channel));
        }

        public ZlgCanDevice(IDeviceOptions options)
        {
            ZlgPlatformGuard.EnsureSupported();
            Options = new ZlgDeviceRTOptionsConfigurator();
            Options.Init((ZlgDeviceOptions)options);
            _options = options;
            _rawDeviceType = (uint)((ZlgDeviceType)Options.DeviceType).Code;
            _deviceIndex = Options.DeviceIndex;
            ThrowIfDisposed();
            try
            {
                var zdt = (ZlgDeviceType)Options.DeviceType;
                var ptr = ZLGCAN.ZCAN_OpenDevice((uint)zdt.Code, Options.DeviceIndex, 0);
                var handle = new ZlgDeviceHandle(ptr);
                if (handle is { IsInvalid: false })
                {
                    _nativeHandler = handle;
                    ApplyConfig(_options);
                    return;
                }

                ZlgErr.ThrowIfInvalid(handle, nameof(ZLGCAN.ZCAN_OpenDevice));
            }
            catch (Exception ex) when (NativeLibraryLoad.IsFailure(ex))
            {
                throw ZlgCanException.NativeLibraryNotFound("Open", ex);
            }
        }


        public ZlgDeviceHandle NativeHandler => _nativeHandler;


        public void Dispose()
        {
            try
            {

                ThrowIfDisposed();
                _nativeHandler.Dispose();
            }
            finally
            {
                _isDisposed = true;
            }
        }

        public ZlgDeviceRTOptionsConfigurator Options { get; }

        IDeviceRTOptionsConfigurator ICanDevice.Options => Options;


        public void ApplyConfig(ICanOptions options)
        {

        }


        private void ThrowIfDisposed()
        {
            if (_isDisposed)
                throw new CanDeviceDisposedException();
        }
    }
}
