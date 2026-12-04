using System;
using System.Collections.Generic;
using Xunit;

namespace MonitorInputSwitch.Tests
{
    /// <summary>Time only moves when the code under test sleeps.</summary>
    sealed class FakeClock : IClock
    {
        public TimeSpan Now;
        public TimeSpan Elapsed { get { return Now; } }
        public void Sleep(int milliseconds) { Now += TimeSpan.FromMilliseconds(milliseconds); }
    }

    /// <summary>
    /// A monitor whose signal is scripted against the fake clock: before the input write it shows <see cref="Before"/>;
    /// after it, <see cref="After"/> decides the reading (null = the monitor does not answer) from the time since the write.
    /// </summary>
    sealed class FakeMonitor : IMonitorPort
    {
        readonly FakeClock clock;
        public uint Before;
        public Func<TimeSpan, uint?> After = since => null;
        public readonly List<byte> Writes = new List<byte>();
        TimeSpan? writtenAt;

        public FakeMonitor(FakeClock clock, uint before)
        {
            this.clock = clock;
            Before = before;
        }

        public uint ReadSignal(int attempts)
        {
            uint? reading = writtenAt == null ? Before : After(clock.Now - writtenAt.Value);
            if (reading == null) throw new ToolException(ExitCodes.Ddc, "ddc", "no reply");
            return reading.Value;
        }

        public void SelectInput(byte lgValue)
        {
            Writes.Add(lgValue);
            writtenAt = clock.Now;
        }
    }

    public class SystemClockTests
    {
        [Fact]
        public void Measures_real_time()
        {
            var clock = new SystemClock();
            clock.Sleep(20);
            Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(15));
        }
    }

    public class CommandsTests : IDisposable
    {
        const uint Pc = 135100, Laptop = 133300, NoSignal = 0;

        readonly TempFile temp = new TempFile();
        readonly FakeClock clock = new FakeClock();
        readonly State state;

        public CommandsTests()
        {
            state = new State(temp.Path_);
            state.Signals["hdmi1"] = Pc;
            state.Signals["dp"] = Laptop;
            state.Signals["hdmi2"] = NoSignal;
            state.LastInput = "hdmi1";
        }

        public void Dispose() { temp.Dispose(); }

        Commands For(FakeMonitor monitor) { return new Commands(monitor, state, clock, "{\"name\":\"LG\"}"); }

        [Fact]
        public void Query_maps_the_signal_to_an_input()
        {
            var result = For(new FakeMonitor(clock, Laptop)).Query();
            Assert.Equal(ExitCodes.Ok, result.ExitCode);
            Assert.Equal("{\"ok\":true,\"input\":\"dp\",\"hfreq\":133300,\"candidates\":[\"dp\"],\"lastInput\":\"hdmi1\",\"monitor\":{\"name\":\"LG\"}}", result.Json);
        }

        [Fact]
        public void Query_reports_an_unlearned_signal_as_unknown()
        {
            Assert.Contains("\"input\":\"unknown\"", For(new FakeMonitor(clock, 74250)).Query().Json);
        }

        [Fact]
        public void Learn_records_the_signal_on_screen()
        {
            var result = For(new FakeMonitor(clock, 148500)).Learn("DisplayPort", null);
            Assert.Equal(148500u, state.Signals["dp"]);
            Assert.Equal("dp", state.LastInput);
            Assert.Contains("\"learned\":\"dp\"", result.Json);
            Assert.Equal(148500u, new State(temp.Path_).Signals["dp"]);
        }

        [Fact]
        public void Learn_with_a_frequency_does_not_change_the_last_input()
        {
            For(new FakeMonitor(clock, Pc)).Learn("dp", 120000);
            Assert.Equal(120000u, state.Signals["dp"]);
            Assert.Equal("hdmi1", state.LastInput);
        }

        [Fact]
        public void Switch_to_the_selected_input_sends_nothing()
        {
            var monitor = new FakeMonitor(clock, Pc);
            var result = For(monitor).Switch("hdmi1", false, 20);
            Assert.Empty(monitor.Writes);
            Assert.Equal(ExitCodes.Ok, result.ExitCode);
            Assert.Contains("\"status\":\"already-selected\"", result.Json);
            Assert.Contains("\"changed\":false", result.Json);
        }

        [Fact]
        public void Force_switches_even_when_selected()
        {
            var monitor = new FakeMonitor(clock, Pc);
            var result = For(monitor).Switch("hdmi1", true, 0);
            Assert.Equal(new byte[] { 0x90 }, monitor.Writes);
            Assert.Contains("\"status\":\"sent\"", result.Json);
        }

        [Fact]
        public void Switch_without_verify_only_sends()
        {
            var monitor = new FakeMonitor(clock, Pc);
            var result = For(monitor).Switch("dp", false, 0);
            Assert.Equal(new byte[] { 0xD0 }, monitor.Writes);
            Assert.Equal(ExitCodes.Ok, result.ExitCode);
            Assert.Equal("dp", new State(temp.Path_).LastInput);
            Assert.Equal(TimeSpan.Zero, clock.Now);
        }

        [Fact]
        public void Switch_is_verified_once_the_new_signal_holds()
        {
            // As measured: the monitor stops answering for ~2.5 s, then shows the laptop's signal.
            var monitor = new FakeMonitor(clock, Pc) { After = since => since.TotalSeconds < 2.5 ? (uint?)null : Laptop + 100 };
            var result = For(monitor).Switch("dp", false, 20);

            Assert.Equal(ExitCodes.Ok, result.ExitCode);
            Assert.Contains("\"status\":\"verified\"", result.Json);
            Assert.Contains("\"previous\":\"hdmi1\"", result.Json);
            Assert.InRange(clock.Now.TotalSeconds, 4, 5);
            Assert.Equal(Laptop + 100, new State(temp.Path_).Signals["dp"]); // re-learned
            Assert.Equal("dp", state.LastInput);
        }

        [Fact]
        public void A_brief_no_signal_while_syncing_is_not_taken_as_the_result()
        {
            var monitor = new FakeMonitor(clock, Pc) { After = since => since.TotalSeconds < 4 ? NoSignal : Laptop };
            var result = For(monitor).Switch("dp", false, 20);
            Assert.Contains("\"status\":\"verified\"", result.Json);
            Assert.Contains("\"hfreq\":133300", result.Json);
        }

        [Fact]
        public void Switching_to_an_empty_input_waits_before_accepting_no_signal()
        {
            var monitor = new FakeMonitor(clock, Pc) { After = since => NoSignal };
            var result = For(monitor).Switch("hdmi2", false, 20);
            Assert.Contains("\"status\":\"verified\"", result.Json);
            Assert.True(clock.Now.TotalSeconds >= 8);
            Assert.Equal("hdmi2", state.LastInput);
        }

        [Fact]
        public void Unchanged_signal_means_the_switch_failed()
        {
            var monitor = new FakeMonitor(clock, Pc) { After = since => Pc };
            var result = For(monitor).Switch("dp", false, 20);
            Assert.Equal(ExitCodes.NotSwitched, result.ExitCode);
            Assert.Contains("\"status\":\"failed\"", result.Json);
            Assert.Contains("\"input\":\"hdmi1\"", result.Json);
            Assert.Equal("hdmi1", state.LastInput);
            Assert.Equal(Laptop, state.Signals["dp"]);
        }

        [Fact]
        public void Identical_signals_cannot_be_confirmed()
        {
            // HDMI 2 and a sleeping laptop on DP both show no signal.
            state.Signals["dp"] = NoSignal;
            state.LastInput = "hdmi2";
            var monitor = new FakeMonitor(clock, NoSignal) { After = since => NoSignal };
            var result = For(monitor).Switch("dp", false, 20);
            Assert.Equal(ExitCodes.NotSwitched, result.ExitCode);
            Assert.Contains("\"status\":\"unconfirmed\"", result.Json);
            Assert.Equal("dp", state.LastInput);
        }

        [Fact]
        public void No_answer_until_the_deadline_is_reported()
        {
            var monitor = new FakeMonitor(clock, Pc);
            var result = For(monitor).Switch("dp", false, 10);
            Assert.Equal(ExitCodes.NotSwitched, result.ExitCode);
            Assert.Contains("\"status\":\"no-reading\"", result.Json);
            Assert.InRange(clock.Now.TotalSeconds, 10, 11);
        }

        [Fact]
        public void A_signal_that_keeps_changing_never_counts()
        {
            var monitor = new FakeMonitor(clock, Pc) { After = since => (uint)(100000 + since.TotalMilliseconds * 10) };
            Assert.Contains("\"status\":\"no-reading\"", For(monitor).Switch("dp", false, 6).Json);
        }

        [Theory]
        [InlineData(-1)]
        [InlineData(121)]
        public void Verify_must_be_within_two_minutes(int seconds)
        {
            var error = Assert.Throws<ToolException>(() => For(new FakeMonitor(clock, Pc)).Switch("dp", false, seconds));
            Assert.Equal(ExitCodes.Usage, error.ExitCode);
        }

        [Fact]
        public void Unknown_target_is_a_usage_error()
        {
            var monitor = new FakeMonitor(clock, Pc);
            Assert.Throws<ToolException>(() => For(monitor).Switch("vga", false, 0));
            Assert.Empty(monitor.Writes);
        }

        [Fact]
        public void Monitor_errors_before_switching_propagate()
        {
            var monitor = new FakeMonitor(clock, Pc);
            monitor.SelectInput(0); // from now on the scripted After (no answer) applies
            monitor.Writes.Clear();
            var error = Assert.Throws<ToolException>(() => For(monitor).Switch("dp", false, 20));
            Assert.Equal(ExitCodes.Ddc, error.ExitCode);
            Assert.Empty(monitor.Writes);
        }
    }
}
