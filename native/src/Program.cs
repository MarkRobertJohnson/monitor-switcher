// MonitorInputSwitch.exe - query and switch the input of an LG monitor driven by an NVIDIA GPU.
//
// Every command prints one JSON object on stdout for callers such as the Stream Deck plugin.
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
using System.Threading;

namespace MonitorInputSwitch
{
    static class Program
    {
        const string UsageText =
            "MonitorInputSwitch.exe query  [--display DISPLAY1]\n" +
            "MonitorInputSwitch.exe switch --input dp|hdmi1|hdmi2 [--force] [--verify SECONDS] [--display DISPLAY1]\n" +
            "    Does nothing when the input is already selected, unless --force is given.\n" +
            "    --verify waits up to SECONDS for the monitor to show the new input's signal.\n" +
            "MonitorInputSwitch.exe learn  --input dp|hdmi1|hdmi2 [--hfreq HZ] [--display DISPLAY1]\n" +
            "    Records the signal now on screen (or HZ) as the given input's.\n" +
            "MonitorInputSwitch.exe list\n" +
            "MonitorInputSwitch.exe dump   [--codes \"AC AE\"] [--display DISPLAY1]";

        static int Main(string[] args)
        {
            Options options;
            try { options = Options.Parse(args); }
            catch (ToolException e) { return Usage(e.Message); }
            if (options.IsHelp) return Usage(null);

            // One DDC/CI conversation at a time: concurrent requests on the bus corrupt each other's replies.
            using (var mutex = new Mutex(false, @"Local\MonitorInputSwitch.Ddc"))
            {
                bool owned = false;
                try
                {
                    try { owned = mutex.WaitOne(TimeSpan.FromSeconds(45)); }
                    catch (AbandonedMutexException) { owned = true; }
                    if (!owned) throw new ToolException(ExitCodes.Ddc, "busy", "Another monitor command is still running.");
                    CommandResult result = Run(options);
                    Console.WriteLine(result.Json);
                    return result.ExitCode;
                }
                catch (ToolException e)
                {
                    if (e.ExitCode == ExitCodes.Usage) return Usage(e.Message);
                    Console.WriteLine(Json.Object("ok", false, "error", e.Code, "message", e.Message));
                    return e.ExitCode;
                }
                catch (Exception e)
                {
                    Console.WriteLine(Json.Object("ok", false, "error", "internal", "message", e.Message));
                    return ExitCodes.Unavailable;
                }
                finally
                {
                    if (owned) mutex.ReleaseMutex();
                }
            }
        }

        static CommandResult Run(Options options)
        {
            switch (options.Command)
            {
                case "list": return List();
                case "dump": return Dump(options);
                case "query":
                case "switch":
                case "learn":
                    break;
                default: throw new ToolException(ExitCodes.Usage, "usage", "Unknown command '" + options.Command + "'.");
            }

            var monitor = Monitor.Choose(Nv.Enumerate(), options.Get("display"));
            var commands = new Commands(new NvMonitorPort(monitor), new State(State.DefaultPath(monitor.Product)), new SystemClock(), monitor.ToJson());
            if (options.Command == "query") return commands.Query();

            if (!options.Has("input")) throw new ToolException(ExitCodes.Usage, "usage", options.Command + " needs --input.");
            if (options.Command == "learn")
            {
                uint hfreq = 0;
                if (options.Has("hfreq") && !uint.TryParse(options.Get("hfreq"), out hfreq))
                    throw new ToolException(ExitCodes.Usage, "usage", "--hfreq takes a frequency in Hz.");
                return commands.Learn(options.Get("input"), options.Has("hfreq") ? (uint?)hfreq : null);
            }

            int verify = 0;
            if (options.Has("verify") && !int.TryParse(options.Get("verify"), out verify))
                throw new ToolException(ExitCodes.Usage, "usage", "--verify takes a number of seconds between 0 and 120.");
            return commands.Switch(options.Get("input"), options.Has("force"), verify);
        }

        static int Usage(string error)
        {
            if (error == null) { Console.WriteLine(UsageText); return ExitCodes.Ok; }
            Console.WriteLine(Json.Object("ok", false, "error", "usage", "message", error));
            Console.Error.WriteLine(UsageText);
            return ExitCodes.Usage;
        }

        static CommandResult List()
        {
            var items = new List<string>();
            foreach (var m in Nv.Enumerate()) items.Add(m.ToJson());
            return new CommandResult(ExitCodes.Ok, Json.Object("ok", true, "monitors", new RawJson("[" + string.Join(",", items.ToArray()) + "]")));
        }

        /// <summary>Diagnostic: reads VCP codes (by default every code an LG 27UN650 advertises).</summary>
        static CommandResult Dump(Options options)
        {
            const string advertised = "02 04 05 08 10 12 14 16 18 1A 52 60 AC AE B2 B6 C0 C6 C8 C9 D6 DF 62 8D " +
                                      "F4 F5 F6 4D 4E 4F 15 F7 F8 F9 E4 E5 E6 E7 E8 E9 EA EB EF FD FE FF";
            string list = options.Has("codes") ? options.Get("codes").Replace(',', ' ') : advertised;
            var monitor = Monitor.Choose(Nv.Enumerate(), options.Get("display"));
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
            return new CommandResult(ExitCodes.Ok, Json.Object("ok", true, "vcp", new RawJson("{" + string.Join(",", values.ToArray()) + "}")));
        }
    }
}
