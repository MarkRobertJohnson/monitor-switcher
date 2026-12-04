using System;
using System.Collections.Generic;
using System.IO;
using Xunit;

namespace MonitorInputSwitch.Tests
{
    public class InputsTests
    {
        [Theory]
        [InlineData("dp", 0xD0)]
        [InlineData("hdmi1", 0x90)]
        [InlineData("hdmi2", 0x91)]
        public void WriteValue_matches_LG_codes(string input, byte expected)
        {
            Assert.Equal(expected, Inputs.WriteValue(input));
        }

        [Theory]
        [InlineData("DisplayPort", "dp")]
        [InlineData(" HDMI1 ", "hdmi1")]
        [InlineData("Hdmi2", "hdmi2")]
        public void Normalize_accepts_common_spellings(string input, string expected)
        {
            Assert.Equal(expected, Inputs.Normalize(input));
        }

        [Theory]
        [InlineData("vga")]
        [InlineData("")]
        [InlineData(null)]
        public void Normalize_rejects_unknown_inputs_as_usage_errors(string input)
        {
            var error = Assert.Throws<ToolException>(() => Inputs.Normalize(input));
            Assert.Equal(ExitCodes.Usage, error.ExitCode);
            Assert.Equal("usage", error.Code);
        }
    }

    public class OptionsTests
    {
        [Fact]
        public void Parses_command_values_and_force_flag()
        {
            var options = Options.Parse(new[] { "SWITCH", "--input", "dp", "--force", "--Verify", "20" });
            Assert.Equal("switch", options.Command);
            Assert.Equal("dp", options.Get("input"));
            Assert.Equal("20", options.Get("verify"));
            Assert.True(options.Has("force"));
            Assert.Null(options.Get("display"));
            Assert.False(options.IsHelp);
        }

        [Theory]
        [InlineData("")]
        [InlineData("help")]
        [InlineData("--help")]
        [InlineData("-h")]
        [InlineData("/?")]
        public void Recognises_help(string commandLine)
        {
            string[] args = commandLine.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            Assert.True(Options.Parse(args).IsHelp);
        }

        [Fact]
        public void Rejects_missing_value()
        {
            var error = Assert.Throws<ToolException>(() => Options.Parse(new[] { "switch", "--input" }));
            Assert.Equal(ExitCodes.Usage, error.ExitCode);
            Assert.Contains("--input", error.Message);
        }

        [Fact]
        public void Rejects_positional_arguments()
        {
            var error = Assert.Throws<ToolException>(() => Options.Parse(new[] { "switch", "dp" }));
            Assert.Contains("'dp'", error.Message);
        }
    }

    public class DdcTests
    {
        static byte[] Reply(byte code, byte result, uint value)
        {
            var reply = new byte[] { 0x6E, 0x88, 0x02, result, code, 0x00,
                (byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value, 0 };
            reply[10] = Ddc.Checksum(0x50, reply, 10);
            return reply;
        }

        [Fact]
        public void Get_request_uses_standard_host_and_checksum()
        {
            byte[] request = Ddc.GetVcpRequest(0xAC);
            Assert.Equal(new byte[] { 0x51, 0x82, 0x01, 0xAC, (byte)(0x6E ^ 0x51 ^ 0x82 ^ 0x01 ^ 0xAC) }, request);
        }

        [Fact]
        public void Lg_input_write_matches_the_packet_LG_firmware_accepts()
        {
            // Same bytes the original C++ switcher sent for HDMI 1.
            byte[] packet = Ddc.LgInputWrite(0x90);
            Assert.Equal(new byte[] { 0x50, 0x84, 0x03, 0xF4, 0x00, 0x90, (byte)(0x6E ^ 0x50 ^ 0x84 ^ 0x03 ^ 0xF4 ^ 0x90) }, packet);
        }

        [Fact]
        public void Parses_a_reply_captured_from_the_LG_27UN650()
        {
            // VCP 0x60 as read on the real monitor: max 0x12, current 0.
            byte[] reply = { 0x6E, 0x88, 0x02, 0x00, 0x60, 0x00, 0x00, 0x12, 0x00, 0x00, 0xC6 };
            string problem;
            Assert.Equal(0x00120000u, Ddc.ParseVcpReply(0x60, reply, out problem));
            Assert.Null(problem);
        }

        [Fact]
        public void Horizontal_frequency_is_the_low_24_bits()
        {
            // 135100 Hz = 0x020FBC, reported as ML=0x02 SH=0x0F SL=0xBC.
            string problem;
            uint? raw = Ddc.ParseVcpReply(0xAC, Reply(0xAC, 0, 0x00020FBC), out problem);
            Assert.Equal(135100u, raw.Value & 0xFFFFFF);
        }

        [Fact]
        public void Garbled_replies_are_reported_not_thrown()
        {
            string problem;
            Assert.Null(Ddc.ParseVcpReply(0xF4, new byte[11], out problem));
            Assert.StartsWith("unexpected reply", problem);

            Assert.Null(Ddc.ParseVcpReply(0xF4, new byte[] { 0x01, 0xF4, 0x48, 0, 0, 0, 0, 0, 0, 0, 0 }, out problem));
            Assert.StartsWith("unexpected reply", problem);

            Assert.Null(Ddc.ParseVcpReply(0xF4, new byte[4], out problem));
            Assert.Equal("short reply", problem);

            Assert.Null(Ddc.ParseVcpReply(0xF4, null, out problem));
        }

        [Fact]
        public void Bad_checksum_is_rejected()
        {
            byte[] reply = Reply(0xAC, 0, 135100);
            reply[10] ^= 0xFF;
            string problem;
            Assert.Null(Ddc.ParseVcpReply(0xAC, reply, out problem));
            Assert.StartsWith("bad checksum", problem);
        }

        [Fact]
        public void Reply_for_another_code_is_rejected()
        {
            string problem;
            Assert.Null(Ddc.ParseVcpReply(0xAC, Reply(0x60, 0, 1), out problem));
        }

        [Fact]
        public void Unsupported_code_throws()
        {
            string problem;
            var error = Assert.Throws<ToolException>(() => Ddc.ParseVcpReply(0xB2, Reply(0xB2, 1, 0), out problem));
            Assert.Equal("unsupported", error.Code);
            Assert.Equal(ExitCodes.Ddc, error.ExitCode);
        }
    }

    public class MonitorTests
    {
        static Monitor Lg(string display) { return new Monitor { Display = display, IsLg = true, Product = 0x774F, Name = "LG HDR 4K", Output = 0x100 }; }
        static Monitor Other(string display) { return new Monitor { Display = display, IsLg = false }; }

        [Fact]
        public void Picks_the_only_LG_monitor()
        {
            var lg = Lg("DISPLAY2");
            Assert.Same(lg, Monitor.Choose(new[] { Other("DISPLAY1"), lg }, null));
        }

        [Fact]
        public void Picks_by_display_name_with_or_without_prefix()
        {
            var lg = Lg("DISPLAY2");
            Assert.Same(lg, Monitor.Choose(new[] { Lg("DISPLAY1"), lg }, @"\\.\display2"));
        }

        [Fact]
        public void Two_LG_monitors_need_a_display_name()
        {
            var error = Assert.Throws<ToolException>(() => Monitor.Choose(new[] { Lg("DISPLAY1"), Lg("DISPLAY2") }, null));
            Assert.Equal("ambiguous", error.Code);
        }

        [Fact]
        public void No_LG_monitor_is_not_found()
        {
            Assert.Equal("not-found", Assert.Throws<ToolException>(() => Monitor.Choose(new[] { Other("DISPLAY1") }, null)).Code);
            Assert.Equal("not-found", Assert.Throws<ToolException>(() => Monitor.Choose(new Monitor[0], "DISPLAY9")).Code);
        }

        [Fact]
        public void Refuses_a_non_LG_monitor_chosen_by_name()
        {
            var error = Assert.Throws<ToolException>(() => Monitor.Choose(new[] { Other("DISPLAY1") }, "DISPLAY1"));
            Assert.Equal("not-lg", error.Code);
            Assert.Equal(ExitCodes.Unavailable, error.ExitCode);
        }

        [Fact]
        public void Describes_itself_as_json()
        {
            Assert.Equal("{\"display\":\"DISPLAY1\",\"name\":\"LG HDR 4K\",\"lg\":true,\"product\":\"0x774F\",\"output\":\"0x100\"}", Lg("DISPLAY1").ToJson());
        }
    }

    public class JsonTests
    {
        [Fact]
        public void Quotes_and_escapes_strings()
        {
            Assert.Equal("\"a\\\"b\\\\c\\u000a\"", Json.Quote("a\"b\\c\n"));
            Assert.Equal("null", Json.Quote(null));
        }

        [Fact]
        public void Writes_objects_with_every_value_type()
        {
            string json = Json.Object("s", "x", "t", true, "f", false, "n", null, "u", 135100u, "i", -3, "raw", new RawJson("[1]"));
            Assert.Equal("{\"s\":\"x\",\"t\":true,\"f\":false,\"n\":null,\"u\":135100,\"i\":-3,\"raw\":[1]}", json);
        }

        [Fact]
        public void Writes_string_arrays()
        {
            Assert.Equal("[\"dp\",\"hdmi1\"]", Json.Array(new[] { "dp", "hdmi1" }));
            Assert.Equal("[]", Json.Array(new string[0]));
        }
    }

    public sealed class TempFile : IDisposable
    {
        public readonly string Folder = Path.Combine(Path.GetTempPath(), "MonitorInputSwitch.Tests", Guid.NewGuid().ToString("N"));
        public string Path_ { get { return Path.Combine(Folder, "signals.txt"); } }
        public void Dispose() { if (Directory.Exists(Folder)) Directory.Delete(Folder, true); }
    }

    public class StateTests : IDisposable
    {
        readonly TempFile temp = new TempFile();
        public void Dispose() { temp.Dispose(); }

        [Fact]
        public void Starts_empty_without_a_file()
        {
            var state = new State(temp.Path_);
            Assert.Empty(state.Signals);
            Assert.Null(state.LastInput);
        }

        [Fact]
        public void Saves_and_reloads()
        {
            var state = new State(temp.Path_);
            state.Signals["dp"] = 133300;
            state.Record("hdmi1", 135100);
            state.Record("hdmi1", 135200); // second save replaces the file

            var reloaded = new State(temp.Path_);
            Assert.Equal("hdmi1", reloaded.LastInput);
            Assert.Equal(133300u, reloaded.Signals["dp"]);
            Assert.Equal(135200u, reloaded.Signals["hdmi1"]);
            Assert.False(File.Exists(temp.Path_ + ".tmp"));
        }

        [Fact]
        public void Ignores_comments_and_malformed_lines()
        {
            Directory.CreateDirectory(temp.Folder);
            File.WriteAllLines(temp.Path_, new[] { "# signal.dp=1", "garbage", "signal.hdmi1=abc", "signal.hdmi2=0", "lastInput = hdmi2" });
            var state = new State(temp.Path_);
            Assert.Equal(new Dictionary<string, uint> { { "hdmi2", 0u } }, state.Signals);
            Assert.Equal("hdmi2", state.LastInput);
        }

        [Theory]
        [InlineData(135100u, 135100u, true)]
        [InlineData(135100u, 135400u, true)]
        [InlineData(135400u, 135100u, true)]
        [InlineData(135100u, 135401u, false)]
        [InlineData(135100u, 133300u, false)]
        [InlineData(0u, 0u, true)]
        public void Same_allows_measurement_tolerance(uint a, uint b, bool same)
        {
            Assert.Equal(same, State.Same(a, b));
        }

        [Fact]
        public void Resolves_unique_ambiguous_and_unknown_signals()
        {
            var state = new State(temp.Path_);
            state.Signals["dp"] = 0;
            state.Signals["hdmi1"] = 135100;
            state.Signals["hdmi2"] = 0;

            Assert.Equal("hdmi1", state.Resolve(135150));
            Assert.Null(state.Resolve(133300));
            Assert.Equal(new[] { "dp", "hdmi2" }, state.Candidates(0));
            Assert.Null(state.Resolve(0));

            state.LastInput = "hdmi2";
            Assert.Equal("hdmi2", state.Resolve(0));
            state.LastInput = "hdmi1";
            Assert.Null(state.Resolve(0));
        }

        [Fact]
        public void Default_path_is_per_monitor_model()
        {
            string path = State.DefaultPath(0x774F);
            Assert.EndsWith(Path.Combine("MonitorInputSwitch", "signals-774F.txt"), path);
        }
    }
}
