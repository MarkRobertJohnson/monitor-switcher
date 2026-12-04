/**
 * The look of a key in every state, and the animated transitions between states. A scene is a function of time
 * (ms since it started); transitions have a duration and then hand over to the scene in `next`.
 */
import type { KeyVisual } from "./render.js";

export interface KeyFace {
	port: string;
	label: string;
}

export interface Scene {
	/** Identifies the state, for logs and tests. */
	name: string;
	draw(t: number): KeyVisual;
	/** Animated scenes are redrawn every frame; static ones are drawn once. */
	animated: boolean;
	/** For transitions: run time in ms, then switch to `next`. */
	duration?: number;
	next?: () => Scene;
}

const colors = {
	background: "#121419",
	idleGlyph: "#59606d",
	idleText: "#8c94a3",
	track: "#252a33",
	active: "#22c55e",
	activeBg: "#0d2416",
	query: "#60a5fa",
	leaving: "#f59e0b",
	arriving: "#38bdf8",
	error: "#ef4444",
	warning: "#facc15",
	white: "#ffffff",
};

const clamp = (n: number, lo = 0, hi = 1): number => Math.max(lo, Math.min(hi, n));
const easeOut = (t: number): number => 1 - Math.pow(1 - clamp(t), 3);
const easeInOut = (t: number): number => {
	const x = clamp(t);
	return x < 0.5 ? 4 * x * x * x : 1 - Math.pow(-2 * x + 2, 3) / 2;
};

function hex(color: string): [number, number, number] {
	const n = parseInt(color.slice(1), 16);
	return [(n >> 16) & 255, (n >> 8) & 255, n & 255];
}

/** Linear blend of two #rrggbb colours. */
export function mix(a: string, b: string, t: number): string {
	const [r1, g1, b1] = hex(a);
	const [r2, g2, b2] = hex(b);
	const k = clamp(t);
	const channel = (x: number, y: number): string =>
		Math.round(x + (y - x) * k)
			.toString(16)
			.padStart(2, "0");
	return `#${channel(r1, r2)}${channel(g1, g2)}${channel(b1, b2)}`;
}

function base(face: KeyFace): KeyVisual {
	return {
		background: colors.background,
		port: face.port,
		portColor: colors.idleText,
		label: face.label,
		labelColor: colors.idleText,
		ringTrack: colors.track,
		glyph: colors.idleGlyph,
		glyphOpacity: 1,
		badge: null,
		badgeColor: colors.white,
	};
}

function activeVisual(face: KeyFace): KeyVisual {
	return {
		...base(face),
		background: colors.activeBg,
		glow: { color: colors.active, opacity: 0.35 },
		portColor: colors.white,
		labelColor: colors.active,
		arc: { from: 0, to: 1, color: colors.active },
		glyph: colors.active,
		screenFill: { color: colors.active, opacity: 0.25 },
		badge: "check",
		badgeColor: colors.white,
	};
}

const still = (name: string, draw: (t: number) => KeyVisual): Scene => ({ name, draw, animated: false });
const looping = (name: string, draw: (t: number) => KeyVisual): Scene => ({ name, draw, animated: true });
const transition = (name: string, duration: number, draw: (t: number) => KeyVisual, next: () => Scene): Scene => ({
	name,
	draw,
	animated: true,
	duration,
	next,
});

/** The monitor is showing this key's input. */
export const selected = (face: KeyFace): Scene => still("selected", () => activeVisual(face));

/** Another input is showing. */
export const inactive = (face: KeyFace): Scene => still("inactive", () => base(face));

/** The current input is not known yet (startup, or a signal the plugin has not learned). */
export const unknown = (face: KeyFace): Scene =>
	still("unknown", () => ({ ...base(face), glyphOpacity: 0.55, badge: "question", badgeColor: colors.idleGlyph }));

/** Asking the monitor which input is showing: a short arc spinning around the ring. */
export const querying = (face: KeyFace): Scene =>
	looping("querying", (t) => {
		const head = (t / 900) % 1;
		return {
			...base(face),
			portColor: colors.white,
			arc: { from: head, to: head + 0.28, color: colors.query },
			glyph: colors.query,
			glow: { color: colors.query, opacity: 0.12 + 0.08 * Math.sin(t / 160) },
		};
	});

/** Pressed while already selected: a confirming double pulse, then settle as selected. */
export const confirm = (face: KeyFace): Scene =>
	transition("confirm",
		1100,
		(t) => {
			const visual = activeVisual(face);
			const cycle = (t % 550) / 550;
			return {
				...visual,
				pulse: { scale: 1 + 0.75 * easeOut(cycle), color: colors.active, opacity: 0.85 * (1 - cycle) },
				badgeScale: 1 + 0.25 * Math.sin(Math.PI * clamp(t / 300)),
			};
		},
		() => selected(face),
	);

/** The input being switched away from: amber ring draining and refilling, glyph fading. */
export const leaving = (face: KeyFace): Scene =>
	looping("leaving", (t) => {
		const phase = (t / 1400) % 1;
		const dim = 0.55 + 0.45 * (0.5 + 0.5 * Math.cos(t / 260));
		return {
			...base(face),
			background: mix(colors.activeBg, colors.background, clamp(t / 600)),
			portColor: colors.white,
			labelColor: colors.leaving,
			arc: { from: phase, to: 1, color: colors.leaving },
			glyph: colors.leaving,
			glyphOpacity: dim,
			screenFill: { color: colors.leaving, opacity: 0.15 },
		};
	});

/**
 * The input being switched to: a ring filling as an estimate of the switch's progress (it slows down as it
 * approaches the end so it never claims completion before the monitor confirms), and a pulsing screen.
 */
export const arriving = (face: KeyFace, expectedMs = 7000): Scene =>
	looping("arriving", (t) => {
		const progress = 0.92 * (1 - Math.exp(-2.2 * (t / expectedMs)));
		const pulse = 0.5 + 0.5 * Math.sin(t / 180);
		return {
			...base(face),
			portColor: colors.white,
			labelColor: colors.arriving,
			glow: { color: colors.arriving, opacity: 0.1 + 0.12 * pulse },
			arc: { from: 0, to: progress, color: colors.arriving },
			glyph: colors.arriving,
			screenFill: { color: colors.arriving, opacity: 0.15 + 0.3 * pulse },
		};
	});

/** Switch confirmed on this key: flash, ring completes, check pops in, then settle as selected. */
export const activate = (face: KeyFace): Scene =>
	transition("activate",
		900,
		(t) => {
			const visual = activeVisual(face);
			const k = t / 900;
			return {
				...visual,
				arc: { from: 0, to: 0.92 + 0.08 * easeOut(k * 3), color: mix(colors.arriving, colors.active, easeOut(k * 2)) },
				glyph: mix(colors.arriving, colors.active, easeOut(k * 2)),
				glow: { color: colors.active, opacity: 0.35 + 0.4 * (1 - easeOut(k)) },
				pulse: { scale: 1 + 1.1 * easeOut(k), color: colors.active, opacity: 0.9 * (1 - k) },
				badgeScale: k < 0.2 ? 0 : 1 + 0.35 * Math.sin(Math.PI * clamp((k - 0.2) / 0.5)) * (k < 0.7 ? 1 : 0),
				flash: 0.55 * (1 - easeOut(k * 4)),
			};
		},
		() => selected(face),
	);

/**
 * No longer selected: the ring unwinds and colours drain to idle grey, then settle as inactive. Starts from the
 * amber "leaving" look after a switch, or from the green selected look (`fromSelected`) when the input changed
 * outside the plugin.
 */
export const deactivate = (face: KeyFace, fromSelected = false): Scene =>
	transition("deactivate",
		750,
		(t) => {
			const k = easeInOut(t / 750);
			const from = fromSelected ? colors.active : colors.leaving;
			return {
				...base(face),
				background: fromSelected ? mix(colors.activeBg, colors.background, k) : colors.background,
				portColor: mix(colors.white, colors.idleText, k),
				labelColor: mix(from, colors.idleText, k),
				arc: { from: k, to: 1, color: mix(from, colors.track, k) },
				glyph: mix(from, colors.idleGlyph, k),
				screenFill: { color: from, opacity: 0.2 * (1 - k) },
			};
		},
		() => inactive(face),
	);

/** A failed switch or query: red shake with a cross (or "!" for errors), then hand over to `then`. */
export const failed = (face: KeyFace, then: Scene, badge: "cross" | "bang" = "cross"): Scene =>
	transition("failed",
		1800,
		(t) => {
			const shake = t < 600 ? Math.sin(t / 22) * 7 * (1 - t / 600) : 0;
			const fade = t > 1300 ? (t - 1300) / 500 : 0;
			return {
				...base(face),
				background: mix("#2a0f12", colors.background, fade),
				glow: { color: colors.error, opacity: 0.35 * (1 - fade) },
				portColor: colors.white,
				labelColor: colors.error,
				arc: { from: 0, to: 1, color: colors.error, opacity: 1 - fade },
				glyph: colors.error,
				screenFill: { color: colors.error, opacity: 0.25 * (1 - fade) },
				badge,
				badgeColor: colors.white,
				badgeScale: t < 150 ? t / 150 : 1 - fade,
				offsetX: shake,
			};
		},
		() => then,
	);

/** Returning to selected after a switch away from this input failed: the drained ring refills green. */
export const restore = (face: KeyFace): Scene =>
	transition("restore",
		800,
		(t) => {
			const k = easeOut(t / 800);
			const visual = activeVisual(face);
			return {
				...visual,
				arc: { from: 0, to: k, color: mix(colors.leaving, colors.active, k) },
				glyph: mix(colors.leaving, colors.active, k),
				labelColor: mix(colors.leaving, colors.active, k),
				badgeScale: k,
			};
		},
		() => selected(face),
	);

/** The switch was sent but could not be confirmed (both inputs look the same): yellow "?" then selected. */
export const unconfirmed = (face: KeyFace): Scene =>
	transition("unconfirmed",
		1600,
		(t) => {
			const blink = 0.5 + 0.5 * Math.cos(t / 120);
			return {
				...base(face),
				portColor: colors.white,
				labelColor: colors.warning,
				arc: { from: 0, to: 1, color: colors.warning, opacity: 0.4 + 0.6 * blink },
				glyph: colors.warning,
				badge: "question",
				badgeColor: colors.warning,
			};
		},
		() => selected(face),
	);
