// DDC/CI over the NVIDIA GPU's I2C bus through nvapi64.dll, which the NVIDIA driver installs. NVAPI exports a
// single function, nvapi_QueryInterface, that returns the others by ID (IDs from NVIDIA's public nvapi_interface.h).
// This is the only hardware-dependent code; it is not unit-tested.

using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace MonitorInputSwitch
{
    static class Nv
    {
        [DllImport("nvapi64.dll", EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
        static extern IntPtr QueryInterface(uint id);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int VoidFn();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int ErrorMessageFn(int status, StringBuilder text);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int EnumDisplayFn(uint index, out IntPtr display);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int DisplayNameFn(IntPtr display, StringBuilder name);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int GpusFromDisplayFn(IntPtr display, [Out] IntPtr[] gpus, out uint count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int OutputIdFn(IntPtr display, out uint output);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int EnumGpusFn([Out] IntPtr[] gpus, out uint count);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int ConnectedOutputsFn(IntPtr gpu, out uint mask);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int EdidFn(IntPtr gpu, uint output, ref Edid edid);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate int I2cFn(IntPtr gpu, ref I2cInfo info);

        // NV_I2C_INFO_V3
        [StructLayout(LayoutKind.Sequential)]
        struct I2cInfo
        {
            public uint Version;
            public uint DisplayMask;
            public byte IsDdcPort;
            public byte DeviceAddress;
            public IntPtr RegisterAddress;
            public uint RegisterAddressSize;
            public IntPtr Data;
            public uint DataSize;
            public uint SpeedDeprecated;
            public int SpeedKhz;
            public byte PortId;
            public uint IsPortIdSet;
        }

        // NV_EDID_V3
        [StructLayout(LayoutKind.Sequential)]
        struct Edid
        {
            public uint Version;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 256)] public byte[] Data;
            public uint Size;
            public uint EdidId;
            public uint Offset;
        }

        const int MaxGpus = 64;
        const int EndEnumeration = -7;

        static bool initialized;
        static ErrorMessageFn errorMessage;
        static I2cFn i2cRead, i2cWrite;

        static T Function<T>(uint id) where T : class
        {
            IntPtr pointer = QueryInterface(id);
            if (pointer == IntPtr.Zero)
                throw new ToolException(ExitCodes.Unavailable, "driver", "This NVIDIA driver does not provide NVAPI function 0x" + id.ToString("X8") + ".");
            return (T)(object)Marshal.GetDelegateForFunctionPointer(pointer, typeof(T));
        }

        static string Message(int status)
        {
            var text = new StringBuilder(64);
            if (errorMessage != null && errorMessage(status, text) == 0) return text + " (" + status + ")";
            return "NVAPI status " + status;
        }

        static void Check(int status, string operation, int exitCode)
        {
            if (status != 0)
                throw new ToolException(exitCode, exitCode == ExitCodes.Ddc ? "ddc" : "driver", operation + " failed: " + Message(status));
        }

        static void Initialize()
        {
            if (initialized) return;
            try { QueryInterface(0); }
            catch (DllNotFoundException) { throw new ToolException(ExitCodes.Unavailable, "driver", "nvapi64.dll not found; an NVIDIA driver is required."); }
            errorMessage = Function<ErrorMessageFn>(0x6C2D048C);
            Check(Function<VoidFn>(0x0150E828)(), "NvAPI_Initialize", ExitCodes.Unavailable);
            i2cRead = Function<I2cFn>(0x2FDE12C5);
            i2cWrite = Function<I2cFn>(0xE812EB07);
            initialized = true;
        }

        static string Strip(string name)
        {
            return name.StartsWith(@"\\.\", StringComparison.Ordinal) ? name.Substring(4) : name;
        }

        static void ReadIdentity(Monitor monitor)
        {
            var edid = new Edid();
            edid.Version = (uint)Marshal.SizeOf(typeof(Edid)) | (3u << 16);
            edid.Data = new byte[256];
            int status = Function<EdidFn>(0x37D32E69)(monitor.Gpu, monitor.Output, ref edid);
            if (status != 0 || edid.Size < 128) return;
            monitor.IsLg = edid.Data[8] == 0x1E && edid.Data[9] == 0x6D; // "GSM", LG's PnP manufacturer ID
            monitor.Product = (ushort)(edid.Data[10] | (edid.Data[11] << 8));
            for (int offset = 54; offset <= 108; offset += 18)
            {
                if (edid.Data[offset] != 0 || edid.Data[offset + 1] != 0 || edid.Data[offset + 2] != 0 || edid.Data[offset + 3] != 0xFC) continue;
                var name = new StringBuilder();
                for (int i = offset + 5; i < offset + 18 && edid.Data[i] >= 32 && edid.Data[i] <= 126; i++) name.Append((char)edid.Data[i]);
                monitor.Name = name.ToString().TrimEnd();
                break;
            }
        }

        /// <summary>Active displays first (they carry Windows names), then connected outputs Windows is not showing.</summary>
        public static List<Monitor> Enumerate()
        {
            Initialize();
            var monitors = new List<Monitor>();
            var enumDisplay = Function<EnumDisplayFn>(0x9ABDD40D);
            var displayName = Function<DisplayNameFn>(0x22A78B05);
            var gpusFromDisplay = Function<GpusFromDisplayFn>(0x34EF9506);
            var outputId = Function<OutputIdFn>(0xD995937E);
            for (uint index = 0; ; index++)
            {
                IntPtr display;
                int status = enumDisplay(index, out display);
                if (status == EndEnumeration) break;
                Check(status, "NvAPI_EnumNvidiaDisplayHandle", ExitCodes.Unavailable);
                var name = new StringBuilder(64);
                Check(displayName(display, name), "NvAPI_GetAssociatedNvidiaDisplayName", ExitCodes.Unavailable);
                var gpus = new IntPtr[MaxGpus];
                uint count;
                uint output;
                if (gpusFromDisplay(display, gpus, out count) != 0 || count != 1) continue;
                if (outputId(display, out output) != 0 || output == 0 || (output & (output - 1)) != 0) continue;
                var monitor = new Monitor { Display = Strip(name.ToString()), Gpu = gpus[0], Output = output };
                ReadIdentity(monitor);
                monitors.Add(monitor);
            }

            var allGpus = new IntPtr[MaxGpus];
            uint gpuCount;
            if (Function<EnumGpusFn>(0xE5AC921F)(allGpus, out gpuCount) == 0)
            {
                var connectedOutputs = Function<ConnectedOutputsFn>(0x1730BFC9);
                for (int g = 0; g < gpuCount; g++)
                {
                    uint mask;
                    if (connectedOutputs(allGpus[g], out mask) != 0) continue;
                    for (int bit = 0; bit < 32; bit++)
                    {
                        uint output = 1u << bit;
                        if ((mask & output) == 0) continue;
                        bool known = false;
                        foreach (var m in monitors) if (m.Gpu == allGpus[g] && m.Output == output) known = true;
                        if (known) continue;
                        var monitor = new Monitor { Gpu = allGpus[g], Output = output };
                        ReadIdentity(monitor);
                        monitors.Add(monitor);
                    }
                }
            }
            return monitors;
        }

        static int Transfer(I2cFn function, Monitor monitor, byte[] data)
        {
            var info = new I2cInfo();
            info.Version = (uint)Marshal.SizeOf(typeof(I2cInfo)) | (3u << 16);
            info.DisplayMask = monitor.Output;
            info.IsDdcPort = 1;
            info.DeviceAddress = Ddc.Device;
            info.SpeedDeprecated = 0xFFFF;
            var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
            try
            {
                info.Data = pin.AddrOfPinnedObject();
                info.DataSize = (uint)data.Length;
                return function(monitor.Gpu, ref info);
            }
            finally { pin.Free(); }
        }

        /// <summary>
        /// DDC/CI Get VCP Feature: the 4 value bytes (MH ML SH SL) as one number. Retries because the monitor drops
        /// or garbles replies while it is busy, notably for a few seconds after an input change.
        /// </summary>
        public static uint ReadVcp(Monitor monitor, byte code, int attempts)
        {
            string last = "no reply";
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                if (attempt > 0) Thread.Sleep(100);
                int status = Transfer(i2cWrite, monitor, Ddc.GetVcpRequest(code));
                if (status != 0) { last = "write: " + Message(status); continue; }
                Thread.Sleep(50); // DDC/CI requires at least 40 ms before the reply is read
                var reply = new byte[11];
                status = Transfer(i2cRead, monitor, reply);
                if (status != 0) { last = "read: " + Message(status); continue; }
                uint? value = Ddc.ParseVcpReply(code, reply, out last);
                if (value.HasValue) return value.Value;
            }
            throw new ToolException(ExitCodes.Ddc, "ddc", "The monitor did not answer DDC/CI (VCP 0x" + code.ToString("X2") + ": " + last + ").");
        }

        public static void WriteLgInput(Monitor monitor, byte value)
        {
            Check(Transfer(i2cWrite, monitor, Ddc.LgInputWrite(value)), "DDC/CI input write", ExitCodes.Ddc);
        }
    }

    sealed class NvMonitorPort : IMonitorPort
    {
        readonly Monitor monitor;
        public NvMonitorPort(Monitor monitor) { this.monitor = monitor; }

        // VCP 0xAC: horizontal frequency of the signal on screen as a 24-bit value (ML SH SL); 0 = no signal.
        public uint ReadSignal(int attempts) { return Nv.ReadVcp(monitor, 0xAC, attempts) & 0xFFFFFF; }

        public void SelectInput(byte lgValue) { Nv.WriteLgInput(monitor, lgValue); }
    }
}
