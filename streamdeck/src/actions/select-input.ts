import streamDeck, {
	type DidReceiveSettingsEvent,
	type KeyAction,
	type KeyDownEvent,
	SingletonAction,
	type WillAppearEvent,
	type WillDisappearEvent,
} from "@elgato/streamdeck";

import { KeyAnimator } from "../animator.js";
import { type InputId, isInput, PORT_NAMES, queryInput, switchInput } from "../monitor.js";
import * as scenes from "../scenes.js";

type Settings = {
	input?: InputId;
	label?: string;
};

type Current = InputId | "unknown" | undefined;

interface Key {
	action: KeyAction<Settings>;
	settings: Settings;
	animator: KeyAnimator;
}

/** How long the monitor may take to show the new input before the switch counts as failed. */
const VERIFY_SECONDS = 20;
/** How often to re-read the input while idle, so changes made with the monitor's own buttons show up. */
const POLL_MS = 20_000;

const logger = streamDeck.logger.createScope("select-input");

/**
 * One key per monitor input. Pressing a key asks the monitor which input it is showing, does nothing if it is the
 * key's input already, and otherwise switches and waits for the monitor to confirm. Every key for the input being
 * left and the input being selected animates through the switch, wherever it sits on the Stream Deck.
 */
export class SelectInput extends SingletonAction<Settings> {
	// The action's UUID in manifest.json. This is what the SDK's @action decorator sets; declaring it directly keeps
	// the code free of decorators, which not every TypeScript toolchain (e.g. the test runner) compiles.
	override readonly manifestId = "com.monitorswitcher.input.select";

	readonly #keys = new Map<string, Key>();
	#current: Current;
	#busy = false;
	#poll: NodeJS.Timeout | undefined;

	override onWillAppear(ev: WillAppearEvent<Settings>): void {
		if (!ev.action.isKey()) return;
		const key: Key = { action: ev.action, settings: ev.payload.settings, animator: new KeyAnimator(ev.action) };
		this.#keys.get(ev.action.id)?.animator.dispose();
		this.#keys.set(ev.action.id, key);
		key.animator.play(this.#still(key));
		this.#poll ??= setInterval(() => void this.#refresh(), POLL_MS);
		if (this.#current === undefined && !this.#busy) void this.#refresh();
	}

	override onWillDisappear(ev: WillDisappearEvent<Settings>): void {
		this.#keys.get(ev.action.id)?.animator.dispose();
		this.#keys.delete(ev.action.id);
		if (this.#keys.size === 0 && this.#poll) {
			clearInterval(this.#poll);
			this.#poll = undefined;
		}
	}

	override onDidReceiveSettings(ev: DidReceiveSettingsEvent<Settings>): void {
		const key = this.#keys.get(ev.action.id);
		if (!key) return;
		key.settings = ev.payload.settings;
		if (!key.animator.scene?.animated) key.animator.play(this.#still(key));
	}

	override async onKeyDown(ev: KeyDownEvent<Settings>): Promise<void> {
		const key = this.#keys.get(ev.action.id);
		if (!key) return;
		key.settings = ev.payload.settings;
		const target = key.settings.input;
		if (!isInput(target)) {
			await ev.action.showAlert();
			return;
		}
		if (this.#busy) {
			await ev.action.showAlert();
			return;
		}
		this.#busy = true;
		try {
			await this.#select(key, target);
		} catch (error) {
			logger.error(`Switch to ${target} failed unexpectedly`, error);
			this.#settleAll();
		} finally {
			this.#busy = false;
		}
	}

	async #select(pressed: Key, target: InputId): Promise<void> {
		// 1. Ask the monitor which input it is showing.
		pressed.animator.play(scenes.querying(this.#face(pressed)));
		const query = await queryInput();
		if (!query.ok) {
			logger.warn(`Query failed: ${query.message}`);
			pressed.animator.play(scenes.failed(this.#face(pressed), this.#still(pressed), "bang"));
			return;
		}
		const current = query.input ?? "unknown";
		this.#current = current;
		logger.info(`Pressed ${target}; monitor shows ${current} (${query.hfreq} Hz)`);

		// 2. Already there: confirm on the pressed key (and any duplicates), nothing is sent to the monitor.
		if (current === target) {
			for (const key of this.#keys.values()) {
				key.animator.play(key.settings.input === target ? scenes.confirm(this.#face(key)) : this.#still(key));
			}
			return;
		}

		// 3. Switch: the current input's keys show it being left, the target's keys show it being selected.
		const leaving = this.#keysFor(current);
		const arriving = this.#keysFor(target);
		for (const key of this.#keys.values()) {
			if (leaving.includes(key)) key.animator.play(scenes.leaving(this.#face(key)));
			else if (arriving.includes(key)) key.animator.play(scenes.arriving(this.#face(key)));
			else key.animator.play(this.#still(key));
		}

		const reply = await switchInput(target, VERIFY_SECONDS);
		logger.info(`Switch to ${target}: ${JSON.stringify(reply)}`);

		// 4. Show the outcome the monitor reported.
		switch (reply.status) {
			case "verified":
			case "sent":
				this.#current = target;
				for (const key of arriving) key.animator.play(scenes.activate(this.#face(key)));
				for (const key of leaving) key.animator.play(scenes.deactivate(this.#face(key)));
				break;
			case "already-selected":
				// The input changed between the query and the switch (e.g. the monitor's own buttons).
				this.#current = target;
				for (const key of arriving) key.animator.play(scenes.confirm(this.#face(key)));
				for (const key of leaving) key.animator.play(scenes.deactivate(this.#face(key)));
				break;
			case "unconfirmed":
				// Sent, but the new input shows the same signal as the old one (e.g. both have nothing connected).
				this.#current = target;
				for (const key of arriving) key.animator.play(scenes.unconfirmed(this.#face(key)));
				for (const key of leaving) key.animator.play(scenes.deactivate(this.#face(key)));
				break;
			case "failed":
				// The monitor is still showing the previous input.
				this.#current = current;
				for (const key of arriving) key.animator.play(scenes.failed(this.#face(key), this.#still(key)));
				for (const key of leaving) key.animator.play(scenes.restore(this.#face(key)));
				break;
			default: {
				// No steady reading, or the helper failed: the state is unknown, so find out again.
				logger.warn(`Switch to ${target} could not be verified: ${reply.message}`);
				this.#current = "unknown";
				for (const key of [...arriving, ...leaving]) {
					key.animator.play(scenes.failed(this.#face(key), this.#still(key), "bang"));
				}
				setTimeout(() => void this.#refresh(), 2500);
				break;
			}
		}
	}

	/** Re-reads the input while idle and animates any change made outside the plugin. */
	async #refresh(): Promise<void> {
		if (this.#busy || this.#keys.size === 0) return;
		this.#busy = true;
		try {
			const query = await queryInput();
			if (!query.ok) {
				logger.debug(`Background query failed: ${query.message}`);
				if (this.#current === undefined) {
					this.#current = "unknown";
					this.#settleAll();
				}
				return;
			}
			const next = query.input ?? "unknown";
			if (next === this.#current) return;
			logger.info(`Monitor input is now ${next} (was ${this.#current ?? "not yet read"})`);
			const previous = this.#current;
			this.#current = next;
			for (const key of this.#keys.values()) {
				const was = previous !== undefined && key.settings.input === previous;
				const now = key.settings.input === next;
				if (was && !now) key.animator.play(scenes.deactivate(this.#face(key), true));
				else if (now && !was) key.animator.play(scenes.activate(this.#face(key)));
				else key.animator.play(this.#still(key));
			}
		} finally {
			this.#busy = false;
		}
	}

	#settleAll(): void {
		for (const key of this.#keys.values()) key.animator.play(this.#still(key));
	}

	#keysFor(input: Current): Key[] {
		return [...this.#keys.values()].filter((key) => key.settings.input === input);
	}

	#face(key: Key): scenes.KeyFace {
		const input = key.settings.input;
		return { port: isInput(input) ? PORT_NAMES[input] : "Set up", label: (key.settings.label ?? "").trim() };
	}

	/** The resting look for a key given the last known input. */
	#still(key: Key): scenes.Scene {
		const face = this.#face(key);
		if (!isInput(key.settings.input) || this.#current === undefined || this.#current === "unknown") return scenes.unknown(face);
		return key.settings.input === this.#current ? scenes.selected(face) : scenes.inactive(face);
	}
}
