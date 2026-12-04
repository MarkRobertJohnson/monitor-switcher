import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import type { QueryReply, SwitchReply } from "../src/monitor.js";

// --- Stream Deck SDK, helper and animator stand-ins -------------------------------------------------------------

const logger = vi.hoisted(() => ({ info: vi.fn(), warn: vi.fn(), error: vi.fn(), debug: vi.fn() }));
vi.mock("@elgato/streamdeck", () => ({
	default: { logger: { createScope: () => logger } },
	action: () => (target: unknown) => target,
	SingletonAction: class {},
}));

const helper = vi.hoisted(() => ({ queryInput: vi.fn(), switchInput: vi.fn() }));
vi.mock("../src/monitor.js", async (importOriginal) => ({ ...(await importOriginal<object>()), ...helper }));

/** Records the scenes each key plays, by key id. */
const played = vi.hoisted(() => new Map<string, string[]>());
const disposed = vi.hoisted(() => new Set<string>());
vi.mock("../src/animator.js", () => ({
	KeyAnimator: class {
		scene: { name: string; animated: boolean } | undefined;
		constructor(private readonly key: { id: string }) {
			played.set(key.id, []);
		}
		play(scene: { name: string; animated: boolean }) {
			this.scene = scene;
			played.get(this.key.id)!.push(scene.name);
		}
		dispose() {
			disposed.add(this.key.id);
		}
	},
}));

const { SelectInput } = await import("../src/actions/select-input.js");

// --- Helpers ----------------------------------------------------------------------------------------------------

type Settings = { input?: string; label?: string };

function key(id: string, settings: Settings) {
	return { id, settings, isKey: () => true, showAlert: vi.fn(async () => {}) };
}

const flush = async () => {
	for (let i = 0; i < 20; i++) await Promise.resolve();
};

const query = (input: string, ok = true): QueryReply => (ok ? { ok, input: input as never, hfreq: 1 } : { ok, error: "ddc", message: "no reply" });

function setup(current = "hdmi1") {
	const plugin = new SelectInput();
	const keys = { dp: key("dp", { input: "dp", label: "Laptop" }), hdmi1: key("hdmi1", { input: "hdmi1", label: "PC" }), hdmi2: key("hdmi2", { input: "hdmi2" }) };
	helper.queryInput.mockResolvedValue(query(current));
	for (const k of Object.values(keys)) plugin.onWillAppear({ action: k, payload: { settings: k.settings } } as never);
	const press = (k: ReturnType<typeof key>) => plugin.onKeyDown({ action: k, payload: { settings: k.settings } } as never);
	const reset = () => {
		for (const list of played.values()) list.length = 0;
	};
	return { plugin, keys, press, reset };
}

const last = (id: string) => played.get(id)!.at(-1);

beforeEach(() => {
	vi.useFakeTimers();
	played.clear();
	disposed.clear();
	helper.queryInput.mockReset();
	helper.switchInput.mockReset();
	Object.values(logger).forEach((fn) => fn.mockReset());
});
afterEach(() => vi.useRealTimers());

// --- Tests ------------------------------------------------------------------------------------------------------

describe("SelectInput", () => {
	it("reads the monitor when keys first appear and animates the selected one in", async () => {
		setup("hdmi1");
		await flush();
		expect(helper.queryInput).toHaveBeenCalledTimes(1);
		expect(played.get("hdmi1")).toEqual(["unknown", "activate"]);
		expect(played.get("dp")).toEqual(["unknown", "inactive"]);
		expect(played.get("hdmi2")).toEqual(["unknown", "inactive"]);
	});

	it("confirms without switching when the input is already selected", async () => {
		const { keys, press, reset } = setup("hdmi1");
		await flush();
		reset();
		await press(keys.hdmi1);
		expect(helper.switchInput).not.toHaveBeenCalled();
		expect(played.get("hdmi1")).toEqual(["querying", "confirm"]);
		expect(played.get("dp")).toEqual(["inactive"]);
	});

	it("animates both ends of a verified switch", async () => {
		const { keys, press, reset } = setup("hdmi1");
		await flush();
		reset();
		helper.switchInput.mockResolvedValue({ ok: true, status: "verified", input: "dp" } satisfies SwitchReply);
		await press(keys.dp);
		expect(helper.switchInput).toHaveBeenCalledWith("dp", 20);
		expect(played.get("dp")).toEqual(["querying", "arriving", "activate"]);
		expect(played.get("hdmi1")).toEqual(["leaving", "deactivate"]);
		expect(played.get("hdmi2")).toEqual(["inactive"]);

		// The plugin now knows DP is showing: pressing it again only confirms.
		reset();
		helper.queryInput.mockResolvedValue(query("dp"));
		await press(keys.dp);
		expect(played.get("dp")).toEqual(["querying", "confirm"]);
	});

	it("shows a failed switch and restores the input that is still showing", async () => {
		const { keys, press, reset } = setup("hdmi1");
		await flush();
		reset();
		helper.switchInput.mockResolvedValue({ ok: false, status: "failed", input: "hdmi1" } satisfies SwitchReply);
		await press(keys.dp);
		expect(played.get("dp")).toEqual(["querying", "arriving", "failed"]);
		expect(played.get("hdmi1")).toEqual(["leaving", "restore"]);
	});

	it("marks an unconfirmed switch as selected after a warning", async () => {
		const { keys, press, reset } = setup("hdmi2");
		await flush();
		reset();
		helper.switchInput.mockResolvedValue({ ok: false, status: "unconfirmed", input: "dp" } satisfies SwitchReply);
		await press(keys.dp);
		expect(played.get("dp")).toEqual(["querying", "arriving", "unconfirmed"]);
		expect(played.get("hdmi2")).toEqual(["leaving", "deactivate"]);
	});

	it("handles the input changing between the query and the switch", async () => {
		const { keys, press, reset } = setup("hdmi1");
		await flush();
		reset();
		helper.switchInput.mockResolvedValue({ ok: true, status: "already-selected", input: "dp" } satisfies SwitchReply);
		await press(keys.dp);
		expect(played.get("dp")).toEqual(["querying", "arriving", "confirm"]);
		expect(played.get("hdmi1")).toEqual(["leaving", "deactivate"]);
	});

	it("treats an unverifiable switch as unknown and reads the monitor again", async () => {
		const { keys, press, reset } = setup("hdmi1");
		await flush();
		reset();
		helper.switchInput.mockResolvedValue({ ok: false, status: "no-reading", message: "no steady signal" } satisfies SwitchReply);
		helper.queryInput.mockResolvedValueOnce(query("hdmi1")).mockResolvedValueOnce(query("dp"));
		await press(keys.dp);
		expect(played.get("dp")).toEqual(["querying", "arriving", "failed"]);
		expect(played.get("hdmi1")).toEqual(["leaving", "failed"]);
		expect(logger.warn).toHaveBeenCalled();

		reset();
		await vi.advanceTimersByTimeAsync(2500);
		expect(helper.queryInput).toHaveBeenCalledTimes(3);
		expect(last("dp")).toBe("activate");
		expect(last("hdmi1")).toBe("inactive");
	});

	it("switches from an unknown input without a leaving key", async () => {
		const { keys, press, reset } = setup("unknown");
		await flush();
		expect(last("hdmi1")).toBe("unknown");
		reset();
		helper.switchInput.mockResolvedValue({ ok: true, status: "verified", input: "dp" } satisfies SwitchReply);
		await press(keys.dp);
		expect(played.get("dp")).toEqual(["querying", "arriving", "activate"]);
		expect(played.get("hdmi1")).toEqual(["unknown"]);
	});

	it("shows an error on the pressed key when the monitor cannot be read", async () => {
		const { keys, press, reset } = setup("hdmi1");
		await flush();
		reset();
		helper.queryInput.mockResolvedValue(query("", false));
		await press(keys.dp);
		expect(helper.switchInput).not.toHaveBeenCalled();
		expect(played.get("dp")).toEqual(["querying", "failed"]);
	});

	it("recovers from an unexpected error", async () => {
		const { keys, press, reset } = setup("hdmi1");
		await flush();
		reset();
		helper.switchInput.mockRejectedValue(new Error("crash"));
		await press(keys.dp);
		expect(logger.error).toHaveBeenCalled();
		expect(last("dp")).toBe("inactive");
		helper.switchInput.mockResolvedValue({ ok: true, status: "verified" });
		await press(keys.dp); // no longer busy
		expect(last("dp")).toBe("activate");
	});

	it("ignores presses while busy and on keys without an input", async () => {
		const { plugin, keys, press } = setup("hdmi1");
		await flush();
		let finish: (reply: SwitchReply) => void = () => {};
		helper.switchInput.mockReturnValue(new Promise<SwitchReply>((resolve) => (finish = resolve)));
		const first = press(keys.dp);
		await flush();
		await press(keys.hdmi2);
		expect(keys.hdmi2.showAlert).toHaveBeenCalled();
		finish({ ok: true, status: "verified" });
		await first;

		const blank = key("blank", {});
		plugin.onWillAppear({ action: blank, payload: { settings: {} } } as never);
		await press(blank);
		expect(blank.showAlert).toHaveBeenCalled();
		expect(last("blank")).toBe("unknown");
	});

	it("ignores events for keys it does not know", async () => {
		const { plugin } = setup("hdmi1");
		await flush();
		const stranger = key("stranger", { input: "dp" });
		await plugin.onKeyDown({ action: stranger, payload: { settings: stranger.settings } } as never);
		plugin.onDidReceiveSettings({ action: stranger, payload: { settings: {} } } as never);
		plugin.onWillAppear({ action: { ...stranger, isKey: () => false }, payload: { settings: {} } } as never);
		expect(played.has("stranger")).toBe(false);
	});

	it("redraws a key when its settings change", async () => {
		const { plugin, keys, reset } = setup("hdmi1");
		await flush();
		reset();
		plugin.onDidReceiveSettings({ action: keys.hdmi2, payload: { settings: { input: "hdmi1" } } } as never);
		expect(played.get("hdmi2")).toEqual(["selected"]);
	});

	it("picks up input changes made on the monitor", async () => {
		const { reset } = setup("hdmi1");
		await flush();
		reset();
		helper.queryInput.mockResolvedValue(query("hdmi1"));
		await vi.advanceTimersByTimeAsync(20_000);
		expect(played.get("hdmi1")).toEqual([]); // nothing changed

		helper.queryInput.mockResolvedValue(query("dp"));
		await vi.advanceTimersByTimeAsync(20_000);
		expect(played.get("hdmi1")).toEqual(["deactivate"]);
		expect(played.get("dp")).toEqual(["activate"]);

		helper.queryInput.mockResolvedValue(query("", false));
		await vi.advanceTimersByTimeAsync(20_000);
		expect(logger.debug).toHaveBeenCalled();
	});

	it("shows keys as unknown when the first read fails", async () => {
		const plugin = new SelectInput();
		helper.queryInput.mockResolvedValue(query("", false));
		const k = key("dp", { input: "dp" });
		plugin.onWillAppear({ action: k, payload: { settings: k.settings } } as never);
		await flush();
		expect(played.get("dp")).toEqual(["unknown", "unknown"]);
	});

	it("stops polling when the last key disappears", async () => {
		const { plugin, keys } = setup("hdmi1");
		await flush();
		for (const k of Object.values(keys)) plugin.onWillDisappear({ action: k } as never);
		expect([...disposed].sort()).toEqual(["dp", "hdmi1", "hdmi2"]);
		helper.queryInput.mockClear();
		await vi.advanceTimersByTimeAsync(60_000);
		expect(helper.queryInput).not.toHaveBeenCalled();
	});
});
