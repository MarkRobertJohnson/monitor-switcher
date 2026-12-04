/**
 * Runs MonitorInputSwitch.exe (built from ../native) and parses its one-line JSON reply. Calls are queued so only
 * one DDC/CI conversation runs at a time; the EXE also holds a system mutex for the same reason.
 */
import { execFile } from "node:child_process";
import path from "node:path";
import { fileURLToPath } from "node:url";

export type InputId = "dp" | "hdmi1" | "hdmi2";
export const INPUTS: readonly InputId[] = ["dp", "hdmi1", "hdmi2"];
export const PORT_NAMES: Record<InputId, string> = { dp: "DP", hdmi1: "HDMI 1", hdmi2: "HDMI 2" };

export const isInput = (value: unknown): value is InputId => INPUTS.includes(value as InputId);

export interface QueryReply {
	ok: boolean;
	input?: InputId | "unknown";
	hfreq?: number;
	candidates?: InputId[];
	error?: string;
	message?: string;
}

export interface SwitchReply extends QueryReply {
	/** already-selected | sent | verified | unconfirmed | failed | no-reading */
	status?: string;
	previous?: InputId | null;
	requested?: InputId;
	changed?: boolean;
}

const helperPath = path.join(path.dirname(fileURLToPath(import.meta.url)), "MonitorInputSwitch.exe");

let queue: Promise<unknown> = Promise.resolve();

function run<T extends QueryReply>(args: string[], timeoutMs: number): Promise<T> {
	const call = queue.then(
		() =>
			new Promise<T>((resolve) => {
				execFile(helperPath, args, { timeout: timeoutMs, windowsHide: true }, (error, stdout, stderr) => {
					const line = stdout.trim().split(/\r?\n/).pop() ?? "";
					try {
						resolve(JSON.parse(line) as T);
					} catch {
						const reason = error?.killed ? "timed out" : (stderr.trim() || error?.message || "no output");
						resolve({ ok: false, error: "helper", message: `MonitorInputSwitch.exe ${args[0]}: ${reason}` } as T);
					}
				});
			}),
	);
	queue = call.catch(() => undefined);
	return call;
}

export const queryInput = (): Promise<QueryReply> => run<QueryReply>(["query"], 15_000);

/** Switches (doing nothing if already selected) and waits for the monitor to show the new input's signal. */
export const switchInput = (input: InputId, verifySeconds: number): Promise<SwitchReply> =>
	run<SwitchReply>(["switch", "--input", input, "--verify", String(verifySeconds)], (verifySeconds + 20) * 1000);
