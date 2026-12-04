import { describe, expect, it } from "vitest";

import * as scenes from "../src/scenes.js";
import { renderKey } from "../src/render.js";

const face: scenes.KeyFace = { port: "DP", label: "Laptop" };

/** Every frame of every scene must render, at the start, middle and end of its run. */
const sample = (scene: scenes.Scene): number[] =>
	scene.duration ? [0, scene.duration / 3, scene.duration / 2, scene.duration - 1] : [0, 250, 1000, 7000, 30000];

const all: scenes.Scene[] = [
	scenes.selected(face),
	scenes.inactive(face),
	scenes.unknown(face),
	scenes.querying(face),
	scenes.confirm(face),
	scenes.leaving(face),
	scenes.arriving(face),
	scenes.activate(face),
	scenes.deactivate(face),
	scenes.deactivate(face, true),
	scenes.failed(face, scenes.inactive(face)),
	scenes.failed(face, scenes.inactive(face), "bang"),
	scenes.restore(face),
	scenes.unconfirmed(face),
];

describe("mix", () => {
	it("blends colours and clamps the ratio", () => {
		expect(scenes.mix("#000000", "#ffffff", 0)).toBe("#000000");
		expect(scenes.mix("#000000", "#ffffff", 1)).toBe("#ffffff");
		expect(scenes.mix("#000000", "#ffffff", 0.5)).toBe("#808080");
		expect(scenes.mix("#102030", "#ffffff", -1)).toBe("#102030");
		expect(scenes.mix("#102030", "#ffffff", 2)).toBe("#ffffff");
	});
});

describe("scenes", () => {
	it.each(all.map((scene) => [scene.name, scene] as const))("%s renders at every sampled time", (_, scene) => {
		for (const t of sample(scene)) {
			const visual = scene.draw(t);
			expect(visual.port).toBe("DP");
			expect(visual.label).toBe("Laptop");
			expect(renderKey(visual)).toMatch(/^<svg[\s\S]*<\/svg>$/);
		}
	});

	it("static states are drawn once, the rest animate", () => {
		for (const scene of all) {
			const isStatic = ["selected", "inactive", "unknown"].includes(scene.name);
			expect(scene.animated).toBe(!isStatic);
		}
	});

	it.each([
		["confirm", scenes.confirm(face), "selected"],
		["activate", scenes.activate(face), "selected"],
		["deactivate", scenes.deactivate(face), "inactive"],
		["failed", scenes.failed(face, scenes.unknown(face)), "unknown"],
		["restore", scenes.restore(face), "selected"],
		["unconfirmed", scenes.unconfirmed(face), "selected"],
	])("%s is a transition that settles on %s", (_, scene, settled) => {
		expect(scene.duration).toBeGreaterThan(0);
		expect(scene.next?.().name).toBe(settled);
	});

	it("selected shows a check and inactive shows none", () => {
		expect(scenes.selected(face).draw(0).badge).toBe("check");
		expect(scenes.inactive(face).draw(0).badge).toBeNull();
		expect(scenes.unknown(face).draw(0).badge).toBe("question");
	});

	it("arriving progress grows but never claims completion", () => {
		const scene = scenes.arriving(face, 7000);
		let previous = -1;
		for (const t of [0, 1000, 3000, 7000, 20000, 120000]) {
			const to = scene.draw(t).arc!.to;
			expect(to).toBeGreaterThanOrEqual(previous);
			expect(to).toBeLessThan(0.93);
			previous = to;
		}
	});

	it("querying spins a constant-length arc", () => {
		const scene = scenes.querying(face);
		for (const t of [0, 300, 899, 1700]) {
			const arc = scene.draw(t).arc!;
			expect(arc.to - arc.from).toBeCloseTo(0.28);
		}
	});

	it("failed shakes at first and fades out its cross", () => {
		const scene = scenes.failed(face, scenes.inactive(face));
		expect(Math.abs(scene.draw(10).offsetX ?? 0)).toBeGreaterThan(0);
		expect(scene.draw(1000).offsetX).toBe(0);
		expect(scene.draw(0).badgeScale).toBe(0);
		expect(scene.draw(1000).badgeScale).toBe(1);
		expect(scene.draw(1799).badgeScale).toBeLessThan(0.01);
	});

	it("deactivate after a switch starts from the dark leaving background", () => {
		expect(scenes.deactivate(face).draw(0).background).toBe("#121419");
		expect(scenes.deactivate(face, true).draw(0).background).toBe("#0d2416");
	});

	it("activate flashes, then pops the check in", () => {
		const scene = scenes.activate(face);
		expect(scene.draw(0).flash).toBeGreaterThan(0.5);
		expect(scene.draw(0).badgeScale).toBe(0);
		expect(scene.draw(899).flash).toBe(0);
		expect(scene.draw(899).badgeScale).toBe(1);
	});
});
