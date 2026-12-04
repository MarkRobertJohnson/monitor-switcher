// MonitorInputSwitch.exe - query and switch the input of an LG monitor driven by an NVIDIA GPU.
//
// Talks DDC/CI over the GPU's I2C bus through nvapi64.dll (installed with the NVIDIA driver), so it
// needs no SDK and no administrator rights. Built with the C# compiler that ships with Windows: see
// build.ps1. Every command prints one JSON object on stdout for callers such as the Stream Deck plugin.
//
// Switching: LG's proprietary VCP 0xF4 written with the alternate host address 0x50 (many LG models
// ignore the standard VCP 0x60 write).
//
// Querying: LG monitors do not report the selected input (VCP 0x60 reads 0 and 0xF4 reads a constant).
// What they do report is the horizontal frequency of the signal on screen (VCP 0xAC), and every source
// has its own: on the reference setup this PC on HDMI1 shows 135.1 kHz, a laptop dock on DisplayPort
// 133.3 kHz, and an empty HDMI2 0 Hz. Each verified switch records the frequency seen on the new
// input, and a query maps the current frequency back to the input it was recorded for. A source that
// changes resolution or refresh rate is re-learned the next time the input is switched to.
//
//   MonitorInputSwitch.exe query  [--display DISPLAY1]
//   MonitorInputSwitch.exe switch --input dp|hdmi1|hdmi2 [--force] [--verify SECONDS] [--display DISPLAY1]
//   MonitorInputSwitch.exe learn  --input dp|hdmi1|hdmi2 [--hfreq HZ] [--display DISPLAY1]
//   MonitorInputSwitch.exe list | dump [--codes "AC AE"]
//
// Exit codes: 0 ok, 1 usage, 2 monitor/driver unavailable, 3 DDC/CI failure, 4 switch failed or unconfirmed.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace MonitorInputSwitch
{
    sealed class ToolException : Exception
    {
        public readonly int ExitCode;
        public readonly string Code;
        public ToolException(int exitCode, string code, string message) : base(message)
        {
            ExitCode = exitCode;
            Code = code;
        }
    }

    static class Inputs
    {
        public static readonly string[] Names = { "dp", "hdmi1", "hdmi2" };

        // LG VCP 0xF4 value that selects each input.
        public static byte WriteValue(string name)
        {
            switch (name)
            {
                case "dp": return 0xD0;
                case "hdmi1": return 0x90;
                case "hdmi2": return 0x91;
                default: throw new ToolException(1, "usage", "Unknown input '" + name + "'. Use dp, hdmi1 or hdmi2.");
            }
        }

        public static string Normalize(string name)
        {
            string lower = name.ToLowerInvariant();
            if (lower == "displayport") lower = "dp";
            WriteValue(lower);
            return lower;
        }
    }

    sealed class Monitor
    {
        public string Display;   // Windows display name (DISPLAY1), or "" when Windows is not showing it
        public IntPtr Gpu;
        public uint Output;      // NVIDIA output mask, exactly one bit set
        public string Name;      // EDID monitor name
        public bool IsLg;
        public ushort Product;
    }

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
        const byte DdcDevice = 0x6E;

        static bool initialized;
        static ErrorMessageFn errorMessage;
        static I2cFn i2cRead, i2cWrite;

        static T Function<T>(uint id) where T : class
        {
            IntPtr pointer = QueryInterface(id);
            if (pointer == IntPtr.Zero)
                throw new ToolException(2, "driver", "This NVIDIA driver does not provide NVAPI function 0x" + id.ToString("X8") + ".");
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
            if (status != 0) throw new ToolException(exitCode, exitCode == 3 ? "ddc" : "driver", operation + " failed: " + Message(status));
        }

        static void Initialize()
        {
            if (initialized) return;
            try { QueryInterface(0); }
            catch (DllNotFoundException) { throw new ToolException(2, "driver", "nvapi64.dll not found; an NVIDIA driver is required."); }
            errorMessage = Function<ErrorMessageFn>(0x6C2D048C);
            Check(Function<VoidFn>(0x0150E828)(), "NvAPI_Initialize", 2);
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
            monitor.Name = "";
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

        // Active displays first (they carry Windows names), then connected outputs Windows is not showing.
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
                Check(status, "NvAPI_EnumNvidiaDisplayHandle", 2);
                var name = new StringBuilder(64);
                Check(displayName(display, name), "NvAPI_GetAssociatedNvidiaDisplayName", 2);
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
                        var monitor = new Monitor { Display = "", Gpu = allGpus[g], Output = output };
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
            info.DeviceAddress = DdcDevice;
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

        static byte Checksum(byte seed, byte[] data, int count)
        {
            byte sum = seed;
            for (int i = 0; i < count; i++) sum ^= data[i];
            return sum;
        }

        // DDC/CI Get VCP Feature. Returns the 4 value bytes (MH ML SH SL) as one number. Retries because the
        // monitor drops or garbles replies while it is busy, notably for a few seconds after an input change.
        public static uint ReadVcp(Monitor monitor, byte code, int attempts)
        {
            string last = "no reply";
            for (int attempt = 0; attempt < attempts; attempt++)
            {
                if (attempt > 0) Thread.Sleep(100);
                byte[] request = { 0x51, 0x82, 0x01, code, 0 };
                request[4] = Checksum(DdcDevice, request, 4);
                int status = Transfer(i2cWrite, monitor, request);
                if (status != 0) { last = "write: " + Message(status); continue; }
                Thread.Sleep(50); // DDC/CI requires at least 40 ms before the reply is read
                var reply = new byte[11];
                status = Transfer(i2cRead, monitor, reply);
                if (status != 0) { last = "read: " + Message(status); continue; }
                if (reply[0] != 0x6E || reply[1] != 0x88 || reply[2] != 0x02 || reply[4] != code)
                {
                    last = "unexpected reply " + BitConverter.ToString(reply);
                    continue;
                }
                if (Checksum(0x50, reply, 10) != reply[10]) { last = "bad checksum " + BitConverter.ToString(reply); continue; }
                if (reply[3] != 0) throw new ToolException(3, "unsupported", "Monitor does not support VCP 0x" + code.ToString("X2") + ".");
                return (uint)((reply[6] << 24) | (reply[7] << 16) | (reply[8] << 8) | reply[9]);
            }
            throw new ToolException(3, "ddc", "The monitor did not answer DDC/CI (VCP 0x" + code.ToString("X2") + ": " + last + ").");
        }

        // VCP 0xAC: horizontal frequency in Hz of the signal on screen, as a 24-bit value (ML SH SL); 0 = no signal.
        public static uint ReadHorizontalFrequency(Monitor monitor, int attempts)
        {
            return ReadVcp(monitor, 0xAC, attempts) & 0xFFFFFF;
        }

        public static void WriteLgInput(Monitor monitor, byte value)
        {
            // The alternate host byte 0x50 is what makes LG firmware accept the proprietary 0xF4 write.
            byte[] packet = { 0x50, 0x84, 0x03, 0xF4, 0x00, value, 0 };
            packet[6] = Checksum(DdcDevice, packet, 6);
            Check(Transfer(i2cWrite, monitor, packet), "DDC/CI input write", 3);
        }
    }

    // What has been learned about each input's signal, kept per monitor model in %LOCALAPPDATA%.
    sealed class State
    {
        const uint Tolerance = 300; // Hz; the monitor reports in 100 Hz steps, and sources differ by more than 1 kHz

        readonly string path;
        public readonly Dictionary<string, uint> Signals = new Dictionary<string, uint>();
        public string LastInput;

        public State(Monitor monitor)
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MonitorInputSwitch");
            path = Path.Combine(folder, "signals-" + monitor.Product.ToString("X4") + ".txt");
            if (!File.Exists(path)) return;
            foreach (var line in File.ReadAllLines(path))
            {
                int equals = line.IndexOf('=');
                if (equals < 0) continue;
                string key = line.Substring(0, equals).Trim();
                string value = line.Substring(equals + 1).Trim();
                uint number;
                if (key == "lastInput") LastInput = value;
                else if (key.StartsWith("signal.", StringComparison.Ordinal) && uint.TryParse(value, out number))
                    Signals[key.Substring(7)] = number;
            }
        }

        public void Save()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            var lines = new List<string>();
            lines.Add("# Learned by MonitorInputSwitch.exe: horizontal frequency (Hz) of the signal seen on each input.");
            if (LastInput != null) lines.Add("lastInput=" + LastInput);
            foreach (var name in Inputs.Names)
                if (Signals.ContainsKey(name)) lines.Add("signal." + name + "=" + Signals[name]);
            string temporary = path + ".tmp";
            File.WriteAllLines(temporary, lines.ToArray());
            if (File.Exists(path)) File.Replace(temporary, path, null);
            else File.Move(temporary, path);
        }

        public static bool Same(uint a, uint b)
        {
            return (a > b ? a - b : b - a) <= Tolerance;
        }

        public List<string> Candidates(uint hfreq)
        {
            var result = new List<string>();
            foreach (var name in Inputs.Names)
                if (Signals.ContainsKey(name) && Same(Signals[name], hfreq)) result.Add(name);
            return result;
        }

        // The input showing this signal, or null. Inputs with identical signals (typically several with
        // nothing connected) are told apart by the last input switched to, when it is one of them.
        public string Resolve(uint hfreq)
        {
            var candidates = Candidates(hfreq);
            if (candidates.Count == 1) return candidates[0];
            if (candidates.Count > 1 && LastInput != null && candidates.Contains(LastInput)) return LastInput;
            return null;
        }

        public void Record(string input, uint hfreq)
        {
            Signals[input] = hfreq;
            LastInput = input;
            Save();
        }
    }

    static class Json
    {
        public static string Quote(string value)
        {
            if (value == null) return "null";
            var sb = new StringBuilder("\"");
            foreach (char c in value)
            {
                if (c == '"' || c == '\\') sb.Append('\\').Append(c);
                else if (c < 32) sb.AppendFormat(CultureInfo.InvariantCulture, "\\u{0:x4}", (int)c);
                else sb.Append(c);
            }
            return sb.Append('"').ToString();
        }

        public static string Object(params object[] pairs)
        {
            var sb = new StringBuilder("{");
            for (int i = 0; i < pairs.Length; i += 2)
            {
                if (i > 0) sb.Append(',');
                sb.Append(Quote((string)pairs[i])).Append(':').Append(Value(pairs[i + 1]));
            }
            return sb.Append('}').ToString();
        }

        public static string Array(IEnumerable<string> items)
        {
            var quoted = new List<string>();
            foreach (var item in items) quoted.Add(Quote(item));
            return "[" + string.Join(",", quoted.ToArray()) + "]";
        }

        static string Value(object value)
        {
            if (value == null) return "null";
            if (value is bool) return (bool)value ? "true" : "false";
            if (value is string) return Quote((string)value);
            if (value is RawJson) return ((RawJson)value).Text;
            return Convert.ToString(value, CultureInfo.InvariantCulture);
        }
    }

    sealed class RawJson
    {
        public readonly string Text;
        public RawJson(string text) { Text = text; }
    }

    static class Program
    {
        static int Main(string[] args)
        {
            string command = args.Length > 0 ? args[0].ToLowerInvariant() : "help";
            var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < args.Length; i++)
            {
                if (!args[i].StartsWith("--", StringComparison.Ordinal)) return Usage("Unexpected argument '" + args[i] + "'.");
                string key = args[i].Substring(2);
                if (key == "force") { options[key] = "true"; continue; }
                if (i + 1 >= args.Length) return Usage("Missing value for --" + key + ".");
                options[key] = args[++i];
            }
            if (command == "help" || command == "--help" || command == "-h" || command == "/?") return Usage(null);

            // One DDC/CI conversation at a time: concurrent requests on the bus corrupt each other's replies.
            using (var mutex = new Mutex(false, @"Local\MonitorInputSwitch.Ddc"))
            {
                bool owned = false;
                try
                {
                    try { owned = mutex.WaitOne(TimeSpan.FromSeconds(45)); }
                    catch (AbandonedMutexException) { owned = true; }
                    if (!owned) throw new ToolException(3, "busy", "Another monitor command is still running.");
                    switch (command)
                    {
                        case "list": return List();
                        case "query": return Query(options);
                        case "switch": return Switch(options);
                        case "learn": return Learn(options);
                        case "dump": return Dump(options);
                        default: return Usage("Unknown command '" + command + "'.");
                    }
                }
                catch (ToolException e)
                {
                    if (e.ExitCode == 1) return Usage(e.Message);
                    Console.WriteLine(Json.Object("ok", false, "error", e.Code, "message", e.Message));
                    return e.ExitCode;
                }
                catch (Exception e)
                {
                    Console.WriteLine(Json.Object("ok", false, "error", "internal", "message", e.Message));
                    return 2;
                }
                finally
                {
                    if (owned) mutex.ReleaseMutex();
                }
            }
        }

        static int Usage(string error)
        {
            const string text =
                "MonitorInputSwitch.exe query  [--display DISPLAY1]\n" +
                "MonitorInputSwitch.exe switch --input dp|hdmi1|hdmi2 [--force] [--verify SECONDS] [--display DISPLAY1]\n" +
                "    Does nothing when the input is already selected, unless --force is given.\n" +
                "    --verify waits up to SECONDS for the monitor to show the new input's signal.\n" +
                "MonitorInputSwitch.exe learn  --input dp|hdmi1|hdmi2 [--hfreq HZ] [--display DISPLAY1]\n" +
                "    Records the signal now on screen (or HZ) as the given input's.\n" +
                "MonitorInputSwitch.exe list\n" +
                "MonitorInputSwitch.exe dump   [--codes \"AC AE\"] [--display DISPLAY1]";
            if (error == null) { Console.WriteLine(text); return 0; }
            Console.WriteLine(Json.Object("ok", false, "error", "usage", "message", error));
            Console.Error.WriteLine(text);
            return 1;
        }

        static string Describe(Monitor m)
        {
            return Json.Object("display", m.Display, "name", m.Name, "lg", m.IsLg,
                "product", "0x" + m.Product.ToString("X4"), "output", "0x" + m.Output.ToString("X"));
        }

        static int List()
        {
            var items = new List<string>();
            foreach (var m in Nv.Enumerate()) items.Add(Describe(m));
            Console.WriteLine(Json.Object("ok", true, "monitors", new RawJson("[" + string.Join(",", items.ToArray()) + "]")));
            return 0;
        }

        static Monitor Select(Dictionary<string, string> options)
        {
            string display = null;
            if (options.ContainsKey("display"))
            {
                display = options["display"];
                if (display.StartsWith(@"\\.\", StringComparison.Ordinal)) display = display.Substring(4);
            }
            Monitor match = null;
            foreach (var m in Nv.Enumerate())
            {
                bool wanted = display == null ? m.IsLg : string.Equals(m.Display, display, StringComparison.OrdinalIgnoreCase);
                if (!wanted) continue;
                if (match != null)
                    throw new ToolException(2, "ambiguous", "More than one LG monitor is connected; pass --display. Run 'list' to see them.");
                match = m;
            }
            if (match == null)
                throw new ToolException(2, "not-found", display == null
                    ? "No LG monitor is connected to an NVIDIA GPU."
                    : display + " is not an NVIDIA-driven display. Run 'list' to see them.");
            if (!match.IsLg)
                throw new ToolException(2, "not-lg", "Refusing to send LG's proprietary input command to a non-LG monitor.");
            return match;
        }

        static string Result(bool ok, string input, uint hfreq, State state, params object[] extra)
        {
            var pairs = new List<object> { "ok", ok, "input", input ?? "unknown", "hfreq", hfreq,
                "candidates", new RawJson(Json.Array(state.Candidates(hfreq))) };
            pairs.AddRange(extra);
            return Json.Object(pairs.ToArray());
        }

        static int Query(Dictionary<string, string> options)
        {
            var monitor = Select(options);
            var state = new State(monitor);
            uint hfreq = Nv.ReadHorizontalFrequency(monitor, 4);
            Console.WriteLine(Result(true, state.Resolve(hfreq), hfreq, state, "lastInput", state.LastInput,
                "monitor", new RawJson(Describe(monitor))));
            return 0;
        }

        static int Learn(Dictionary<string, string> options)
        {
            if (!options.ContainsKey("input")) return Usage("learn needs --input.");
            string input = Inputs.Normalize(options["input"]);
            var monitor = Select(options);
            var state = new State(monitor);
            uint hfreq;
            if (options.ContainsKey("hfreq"))
            {
                if (!uint.TryParse(options["hfreq"], out hfreq)) return Usage("--hfreq takes a frequency in Hz.");
                state.Signals[input] = hfreq;
                state.Save();
            }
            else
            {
                hfreq = Nv.ReadHorizontalFrequency(monitor, 4);
                state.Record(input, hfreq);
            }
            Console.WriteLine(Result(true, state.Resolve(Nv.ReadHorizontalFrequency(monitor, 4)), hfreq, state, "learned", input));
            return 0;
        }

        static int Switch(Dictionary<string, string> options)
        {
            if (!options.ContainsKey("input")) return Usage("switch needs --input.");
            string target = Inputs.Normalize(options["input"]);
            int verifySeconds = 0;
            if (options.ContainsKey("verify") && (!int.TryParse(options["verify"], out verifySeconds) || verifySeconds < 0 || verifySeconds > 120))
                return Usage("--verify takes a number of seconds between 0 and 120.");

            var monitor = Select(options);
            var state = new State(monitor);
            uint before = Nv.ReadHorizontalFrequency(monitor, 4);
            string previous = state.Resolve(before);
            if (previous == target && !options.ContainsKey("force"))
            {
                Console.WriteLine(Result(true, previous, before, state, "changed", false, "status", "already-selected", "previous", previous));
                return 0;
            }

            Nv.WriteLgInput(monitor, Inputs.WriteValue(target));
            if (verifySeconds == 0)
            {
                state.LastInput = target;
                state.Save();
                Console.WriteLine(Result(true, target, before, state, "changed", true, "status", "sent", "previous", previous));
                return 0;
            }

            // The monitor takes a few seconds to change input and answers DDC/CI erratically meanwhile, and the
            // signal can read 0 while the new source syncs. Wait for a reading that holds steady.
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var deadline = TimeSpan.FromSeconds(verifySeconds);
            uint? stable = null, last = null;
            TimeSpan steadySince = TimeSpan.Zero;
            Thread.Sleep(1500);
            while (clock.Elapsed < deadline)
            {
                uint now;
                try { now = Nv.ReadHorizontalFrequency(monitor, 1); }
                catch (ToolException) { last = null; Thread.Sleep(500); continue; }
                if (last == null || !State.Same(last.Value, now)) { last = now; steadySince = clock.Elapsed; }
                // A changed signal is final once it holds for 1.5 s. "No signal", or no change at all, could
                // still be the input syncing, so those wait for 8 s before counting.
                bool changed = !State.Same(now, before);
                TimeSpan hold = changed && now != 0 ? TimeSpan.FromSeconds(1.5) : TimeSpan.FromSeconds(3);
                TimeSpan earliest = changed && now != 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(8);
                if (clock.Elapsed - steadySince >= hold && clock.Elapsed >= earliest) { stable = now; break; }
                Thread.Sleep(500);
            }

            if (stable == null)
            {
                Console.WriteLine(Json.Object("ok", false, "input", "unknown", "requested", target, "previous", previous,
                    "status", "no-reading", "error", "not-verified",
                    "message", "The monitor did not report a steady signal within " + verifySeconds + " seconds."));
                return 4;
            }

            uint after = stable.Value;
            if (!State.Same(after, before))
            {
                // The picture changed: the switch happened. Remember this signal for the new input.
                state.Record(target, after);
                Console.WriteLine(Result(true, target, after, state, "changed", true, "status", "verified", "previous", previous,
                    "requested", target));
                return 0;
            }

            // Same signal as before. If the target is known to look identical (e.g. both inputs have nothing
            // connected) the switch cannot be confirmed; otherwise it did not happen.
            bool indistinguishable = state.Signals.ContainsKey(target) && State.Same(state.Signals[target], after);
            if (indistinguishable)
            {
                state.LastInput = target;
                state.Save();
                Console.WriteLine(Result(false, target, after, state, "changed", true, "status", "unconfirmed", "previous", previous,
                    "requested", target, "error", "unconfirmed",
                    "message", "The new input shows the same signal as the old one, so the change cannot be confirmed."));
                return 4;
            }
            Console.WriteLine(Result(false, previous, after, state, "changed", false, "status", "failed", "previous", previous,
                "requested", target, "error", "not-switched",
                "message", "The monitor is still showing the previous signal; the input did not change."));
            return 4;
        }

        // Diagnostic: reads VCP codes (by default every code an LG 27UN650 advertises).
        static int Dump(Dictionary<string, string> options)
        {
            const string advertised = "02 04 05 08 10 12 14 16 18 1A 52 60 AC AE B2 B6 C0 C6 C8 C9 D6 DF 62 8D " +
                                      "F4 F5 F6 4D 4E 4F 15 F7 F8 F9 E4 E5 E6 E7 E8 E9 EA EB EF FD FE FF";
            string list = options.ContainsKey("codes") ? options["codes"].Replace(',', ' ') : advertised;
            var monitor = Select(options);
            var values = new List<string>();
            foreach (var text in list.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                byte code = byte.Parse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture);
                string value;
                try
                {
                    uint raw = Nv.ReadVcp(monitor, code, 4);
                    value = Json.Object("max", raw >> 16, "cur", raw & 0xFFFF);
                }
                catch (ToolException e) { value = Json.Quote(e.Code); }
                values.Add(Json.Quote(code.ToString("X2")) + ":" + value);
            }
            Console.WriteLine(Json.Object("ok", true, "vcp", new RawJson("{" + string.Join(",", values.ToArray()) + "}")));
            return 0;
        }
    }
}
