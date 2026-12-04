import { beforeEach, describe, expect, it, vi } from "vitest";

type Callback = (error: (Error & { killed?: boolean }) | null, stdout: string, stderr: string) => void;

const execFile = vi.hoisted(() => vi.fn());
vi.mock("node:child_process", () => ({ execFile }));

const { INPUTS, isInput, PORT_NAMES, queryInput, switchInput } = await import("../src/monitor.js");

/** Makes the next helper run finish with the given output. */
function reply(stdout: string, error: (Error & { killed?: boolean }) | null = null, stderr = "") {
	execFile.mockImplementationOnce((_file: string, _args: string[], _options: object, callback: Callback) => {
		setTimeout(() => callback(error, stdout, stderr), 5);
	});
}

describe("monitor helper", () => {
	beforeEach(() => execFile.mockReset());

	it("knows the inputs and their port names", () => {
		expect(INPUTS).toEqual(["dp", "hdmi1", "hdmi2"]);
		expect(PORT_NAMES.hdmi2).toBe("HDMI 2");
		expect(isInput("dp")).toBe(true);
		expect(isInput("vga")).toBe(false);
		expect(isInput(undefined)).toBe(false);
	});

	it("runs query next to the plugin and parses its JSON", async () => {
		reply('{"ok":true,"input":"hdmi1","hfreq":135100,"candidates":["hdmi1"]}\r\n');
		const result = await queryInput();
		expect(result).toMatchObject({ ok: true, input: "hdmi1", hfreq: 135100 });
		const [file, args, options] = execFile.mock.calls[0];
		expect(file).toMatch(/MonitorInputSwitch\.exe$/);
		expect(args).toEqual(["query"]);
		expect(options).toMatchObject({ timeout: 15_000, windowsHide: true });
	});

	it("passes the target and verify time to switch, with headroom on the timeout", async () => {
		reply('{"ok":false,"status":"failed","input":"hdmi1"}', Object.assign(new Error("exit 4"), { killed: false }));
		const result = await switchInput("dp", 20);
		expect(result).toMatchObject({ ok: false, status: "failed" });
		const [, args, options] = execFile.mock.calls[0];
		expect(args).toEqual(["switch", "--input", "dp", "--verify", "20"]);
		expect(options).toMatchObject({ timeout: 40_000 });
	});

	it("uses the last line when the helper prints more than one", async () => {
		reply('noise\n{"ok":true,"input":"dp"}');
		expect((await queryInput()).input).toBe("dp");
	});

	it("reports a timeout", async () => {
		reply("", Object.assign(new Error("killed"), { killed: true }));
		expect(await queryInput()).toEqual({ ok: false, error: "helper", message: "MonitorInputSwitch.exe query: timed out" });
	});

	it("reports stderr, then the error, when there is no JSON", async () => {
		reply("", null, "boom");
		expect((await queryInput()).message).toBe("MonitorInputSwitch.exe query: boom");
		reply("not json", new Error("spawn ENOENT"));
		expect((await queryInput()).message).toBe("MonitorInputSwitch.exe query: spawn ENOENT");
		reply("");
		expect((await queryInput()).message).toBe("MonitorInputSwitch.exe query: no output");
	});

	it("runs one helper at a time", async () => {
		let finishFirst: () => void = () => {};
		execFile.mockImplementationOnce((_file: string, _args: string[], _options: object, callback: Callback) => {
			finishFirst = () => callback(null, '{"ok":true,"input":"hdmi1"}', "");
		});
		reply('{"ok":true,"status":"verified"}');
		const first = queryInput();
		const second = switchInput("dp", 5);
		await vi.waitFor(() => expect(execFile).toHaveBeenCalledTimes(1));
		await new Promise((resolve) => setTimeout(resolve, 20));
		expect(execFile).toHaveBeenCalledTimes(1); // the switch waits for the query to finish
		finishFirst();
		await first;
		await vi.waitFor(() => expect(execFile).toHaveBeenCalledTimes(2));
		expect((await second).status).toBe("verified");
	});
});
