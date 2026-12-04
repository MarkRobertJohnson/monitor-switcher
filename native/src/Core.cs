// Hardware-independent logic of MonitorInputSwitch.exe: argument parsing, DDC/CI packet encoding, the learned
// signal table, monitor selection and the query / learn / switch commands. Everything that touches the GPU is in
// Nvapi.cs behind IMonitorPort, so this file is what the unit tests in native/tests exercise.
//
// Kept to C# 5 so it builds with the csc.exe that ships with the .NET Framework (see build.ps1).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace MonitorInputSwitch
{
    public sealed class ToolException : Exception
    {
        public readonly int ExitCode;
        public readonly string Code;
        public ToolException(int exitCode, string code, string message) : base(message)
        {
            ExitCode = exitCode;
            Code = code;
        }
    }

    public static class ExitCodes
    {
        public const int Ok = 0, Usage = 1, Unavailable = 2, Ddc = 3, NotSwitched = 4;
    }

    public static class Inputs
    {
        public static readonly string[] Names = { "dp", "hdmi1", "hdmi2" };

        /// <summary>LG VCP 0xF4 value that selects the input.</summary>
        public static byte WriteValue(string name)
        {
            switch (name)
            {
                case "dp": return 0xD0;
                case "hdmi1": return 0x90;
                case "hdmi2": return 0x91;
                default: throw new ToolException(ExitCodes.Usage, "usage", "Unknown input '" + name + "'. Use dp, hdmi1 or hdmi2.");
            }
        }

        public static string Normalize(string name)
        {
            string lower = (name ?? "").Trim().ToLowerInvariant();
            if (lower == "displayport") lower = "dp";
            WriteValue(lower);
            return lower;
        }
    }

    /// <summary>A command line: the command and its --options ("--force" is the only flag without a value).</summary>
    public sealed class Options
    {
        public string Command;
        public readonly Dictionary<string, string> Values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public static Options Parse(string[] args)
        {
            var options = new Options { Command = args.Length > 0 ? args[0].ToLowerInvariant() : "help" };
            for (int i = 1; i < args.Length; i++)
            {
                if (!args[i].StartsWith("--", StringComparison.Ordinal))
                    throw new ToolException(ExitCodes.Usage, "usage", "Unexpected argument '" + args[i] + "'.");
                string key = args[i].Substring(2);
                if (key == "force") { options.Values[key] = "true"; continue; }
                if (i + 1 >= args.Length) throw new ToolException(ExitCodes.Usage, "usage", "Missing value for --" + key + ".");
                options.Values[key] = args[++i];
            }
            return options;
        }

        public bool Has(string key) { return Values.ContainsKey(key); }

        public string Get(string key) { return Values.ContainsKey(key) ? Values[key] : null; }

        public bool IsHelp
        {
            get { return Command == "help" || Command == "--help" || Command == "-h" || Command == "/?"; }
        }
    }

    /// <summary>DDC/CI packets as written to and read from I2C device 0x6E.</summary>
    public static class Ddc
    {
        public const byte Device = 0x6E;

        public static byte Checksum(byte seed, byte[] data, int count)
        {
            byte sum = seed;
            for (int i = 0; i < count; i++) sum ^= data[i];
            return sum;
        }

        /// <summary>Get VCP Feature request with the standard host address 0x51.</summary>
        public static byte[] GetVcpRequest(byte code)
        {
            byte[] request = { 0x51, 0x82, 0x01, code, 0 };
            request[4] = Checksum(Device, request, 4);
            return request;
        }

        /// <summary>LG's input select: VCP 0xF4 written with the alternate host address 0x50, which LG firmware requires.</summary>
        public static byte[] LgInputWrite(byte value)
        {
            byte[] packet = { 0x50, 0x84, 0x03, 0xF4, 0x00, value, 0 };
            packet[6] = Checksum(Device, packet, 6);
            return packet;
        }

        /// <summary>
        /// Decodes a Get VCP Feature reply into its four value bytes (MH ML SH SL). Returns null with a reason when
        /// the reply is garbled, which happens while the monitor is busy; throws when the monitor rejects the code.
        /// </summary>
        public static uint? ParseVcpReply(byte code, byte[] reply, out string problem)
        {
            problem = null;
            if (reply == null || reply.Length < 11) { problem = "short reply"; return null; }
            if (reply[0] != 0x6E || reply[1] != 0x88 || reply[2] != 0x02 || reply[4] != code)
            {
                problem = "unexpected reply " + BitConverter.ToString(reply);
                return null;
            }
            if (Checksum(0x50, reply, 10) != reply[10]) { problem = "bad checksum " + BitConverter.ToString(reply); return null; }
            if (reply[3] != 0)
                throw new ToolException(ExitCodes.Ddc, "unsupported", "Monitor does not support VCP 0x" + code.ToString("X2") + ".");
            return (uint)((reply[6] << 24) | (reply[7] << 16) | (reply[8] << 8) | reply[9]);
        }
    }

    public sealed class Monitor
    {
        public string Display = "";   // Windows display name (DISPLAY1), or "" when Windows is not showing it
        public IntPtr Gpu;
        public uint Output;           // NVIDIA output mask, exactly one bit set
        public string Name = "";      // EDID monitor name
        public bool IsLg;
        public ushort Product;

        public string ToJson()
        {
            return Json.Object("display", Display, "name", Name, "lg", IsLg,
                "product", "0x" + Product.ToString("X4"), "output", "0x" + Output.ToString("X"));
        }

        /// <summary>The single LG monitor, or the one Windows calls <paramref name="display"/>.</summary>
        public static Monitor Choose(IEnumerable<Monitor> monitors, string display)
        {
            if (display != null && display.StartsWith(@"\\.\", StringComparison.Ordinal)) display = display.Substring(4);
            Monitor match = null;
            foreach (var m in monitors)
            {
                bool wanted = display == null ? m.IsLg : string.Equals(m.Display, display, StringComparison.OrdinalIgnoreCase);
                if (!wanted) continue;
                if (match != null)
                    throw new ToolException(ExitCodes.Unavailable, "ambiguous", "More than one LG monitor is connected; pass --display. Run 'list' to see them.");
                match = m;
            }
            if (match == null)
                throw new ToolException(ExitCodes.Unavailable, "not-found", display == null
                    ? "No LG monitor is connected to an NVIDIA GPU."
                    : display + " is not an NVIDIA-driven display. Run 'list' to see them.");
            if (!match.IsLg)
                throw new ToolException(ExitCodes.Unavailable, "not-lg", "Refusing to send LG's proprietary input command to a non-LG monitor.");
            return match;
        }
    }

    /// <summary>What has been learned about each input's signal, kept per monitor model.</summary>
    public sealed class State
    {
        /// <summary>Hz. The monitor reports in 100 Hz steps, and different sources differ by more than 1 kHz.</summary>
        public const uint Tolerance = 300;

        readonly string path;
        public readonly Dictionary<string, uint> Signals = new Dictionary<string, uint>();
        public string LastInput;

        public State(string path)
        {
            this.path = path;
            if (!File.Exists(path)) return;
            foreach (var line in File.ReadAllLines(path))
            {
                int equals = line.IndexOf('=');
                if (equals < 0 || line.TrimStart().StartsWith("#", StringComparison.Ordinal)) continue;
                string key = line.Substring(0, equals).Trim();
                string value = line.Substring(equals + 1).Trim();
                uint number;
                if (key == "lastInput") LastInput = value;
                else if (key.StartsWith("signal.", StringComparison.Ordinal) && uint.TryParse(value, out number))
                    Signals[key.Substring(7)] = number;
            }
        }

        public static string DefaultPath(ushort product)
        {
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MonitorInputSwitch");
            return Path.Combine(folder, "signals-" + product.ToString("X4") + ".txt");
        }

        public void Save()
        {
            string folder = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(folder)) Directory.CreateDirectory(folder);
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

        /// <summary>
        /// The input showing this signal, or null. Inputs with identical signals (typically several with nothing
        /// connected) are told apart by the last input switched to, when it is one of them.
        /// </summary>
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

    public static class Json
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

    public sealed class RawJson
    {
        public readonly string Text;
        public RawJson(string text) { Text = text; }
    }

    /// <summary>The selected monitor's DDC/CI channel.</summary>
    public interface IMonitorPort
    {
        /// <summary>Horizontal frequency (Hz) of the signal on screen, 0 = no signal. Throws ToolException when the monitor does not answer.</summary>
        uint ReadSignal(int attempts);
        void SelectInput(byte lgValue);
    }

    public interface IClock
    {
        TimeSpan Elapsed { get; }
        void Sleep(int milliseconds);
    }

    public sealed class SystemClock : IClock
    {
        readonly System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        public TimeSpan Elapsed { get { return watch.Elapsed; } }
        public void Sleep(int milliseconds) { System.Threading.Thread.Sleep(milliseconds); }
    }

    public sealed class CommandResult
    {
        public readonly int ExitCode;
        public readonly string Json;
        public CommandResult(int exitCode, string json)
        {
            ExitCode = exitCode;
            Json = json;
        }
    }

    /// <summary>The query, learn and switch commands against one monitor.</summary>
    public sealed class Commands
    {
        readonly IMonitorPort port;
        readonly State state;
        readonly IClock clock;
        readonly string monitorJson;

        public Commands(IMonitorPort port, State state, IClock clock, string monitorJson)
        {
            this.port = port;
            this.state = state;
            this.clock = clock;
            this.monitorJson = monitorJson ?? "null";
        }

        string Result(bool ok, string input, uint hfreq, params object[] extra)
        {
            var pairs = new List<object> { "ok", ok, "input", input ?? "unknown", "hfreq", hfreq,
                "candidates", new RawJson(Json.Array(state.Candidates(hfreq))) };
            pairs.AddRange(extra);
            return Json.Object(pairs.ToArray());
        }

        public CommandResult Query()
        {
            uint hfreq = port.ReadSignal(4);
            return new CommandResult(ExitCodes.Ok, Result(true, state.Resolve(hfreq), hfreq,
                "lastInput", state.LastInput, "monitor", new RawJson(monitorJson)));
        }

        /// <summary>Records the signal on screen (or <paramref name="hfreq"/>) as <paramref name="input"/>'s.</summary>
        public CommandResult Learn(string input, uint? hfreq)
        {
            input = Inputs.Normalize(input);
            uint learned;
            if (hfreq.HasValue)
            {
                learned = hfreq.Value;
                state.Signals[input] = learned;
                state.Save();
            }
            else
            {
                learned = port.ReadSignal(4);
                state.Record(input, learned);
            }
            return new CommandResult(ExitCodes.Ok, Result(true, state.Resolve(port.ReadSignal(4)), learned, "learned", input));
        }

        /// <summary>
        /// Switches to <paramref name="target"/> unless it is already showing (or <paramref name="force"/>), then
        /// with <paramref name="verifySeconds"/> &gt; 0 waits for the monitor's signal to change and hold steady.
        /// </summary>
        public CommandResult Switch(string target, bool force, int verifySeconds)
        {
            target = Inputs.Normalize(target);
            if (verifySeconds < 0 || verifySeconds > 120)
                throw new ToolException(ExitCodes.Usage, "usage", "--verify takes a number of seconds between 0 and 120.");

            uint before = port.ReadSignal(4);
            string previous = state.Resolve(before);
            if (previous == target && !force)
                return new CommandResult(ExitCodes.Ok, Result(true, previous, before, "changed", false, "status", "already-selected", "previous", previous));

            port.SelectInput(Inputs.WriteValue(target));
            if (verifySeconds == 0)
            {
                state.LastInput = target;
                state.Save();
                return new CommandResult(ExitCodes.Ok, Result(true, target, before, "changed", true, "status", "sent", "previous", previous));
            }

            uint? stable = WaitForSteadySignal(before, TimeSpan.FromSeconds(verifySeconds));
            if (stable == null)
            {
                return new CommandResult(ExitCodes.NotSwitched, Json.Object("ok", false, "input", "unknown", "requested", target,
                    "previous", previous, "status", "no-reading", "error", "not-verified",
                    "message", "The monitor did not report a steady signal within " + verifySeconds + " seconds."));
            }

            uint after = stable.Value;
            if (!State.Same(after, before))
            {
                // The picture changed, so the switch happened. Remember this signal for the new input.
                state.Record(target, after);
                return new CommandResult(ExitCodes.Ok, Result(true, target, after, "changed", true, "status", "verified",
                    "previous", previous, "requested", target));
            }

            // Same signal as before. If the target is known to look identical (e.g. both inputs have nothing
            // connected) the switch cannot be confirmed; otherwise it did not happen.
            if (state.Signals.ContainsKey(target) && State.Same(state.Signals[target], after))
            {
                state.LastInput = target;
                state.Save();
                return new CommandResult(ExitCodes.NotSwitched, Result(false, target, after, "changed", true, "status", "unconfirmed",
                    "previous", previous, "requested", target, "error", "unconfirmed",
                    "message", "The new input shows the same signal as the old one, so the change cannot be confirmed."));
            }
            return new CommandResult(ExitCodes.NotSwitched, Result(false, previous, after, "changed", false, "status", "failed",
                "previous", previous, "requested", target, "error", "not-switched",
                "message", "The monitor is still showing the previous signal; the input did not change."));
        }

        /// <summary>
        /// The monitor takes a few seconds to change input, answers DDC/CI erratically meanwhile, and can read 0
        /// while the new source syncs. A changed signal counts once it holds for 1.5 s; "no signal", or no change
        /// at all, could still be the input syncing, so those must hold for 3 s and not before 8 s have passed.
        /// </summary>
        uint? WaitForSteadySignal(uint before, TimeSpan deadline)
        {
            TimeSpan start = clock.Elapsed;
            uint? last = null;
            TimeSpan steadySince = TimeSpan.Zero;
            clock.Sleep(1500);
            while (clock.Elapsed - start < deadline)
            {
                TimeSpan now = clock.Elapsed - start;
                uint reading;
                try { reading = port.ReadSignal(1); }
                catch (ToolException) { last = null; clock.Sleep(500); continue; }
                if (last == null || !State.Same(last.Value, reading)) { last = reading; steadySince = now; }
                bool changed = !State.Same(reading, before) && reading != 0;
                TimeSpan hold = changed ? TimeSpan.FromSeconds(1.5) : TimeSpan.FromSeconds(3);
                TimeSpan earliest = changed ? TimeSpan.Zero : TimeSpan.FromSeconds(8);
                if (now - steadySince >= hold && now >= earliest) return reading;
                clock.Sleep(500);
            }
            return null;
        }
    }
}
