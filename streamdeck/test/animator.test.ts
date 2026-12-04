import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

import { KeyAnimator } from "../src/animator.js";
import type { Scene } from "../src/scenes.js";
import * as scenes from "../src/scenes.js";

const face = { port: "HDMI 1", label: "PC" };

function fakeKey() {
	return { setImage: vi.fn(async (_image?: string) => {}) };
}

describe("KeyAnimator", () => {
	beforeEach(() => {
		vi.useFakeTimers();
		vi.setSystemTime(0);
	});
	afterEach(() => vi.useRealTimers());

	it("draws a static scene once", () => {
		const key = fakeKey();
		const animator = new KeyAnimator(key as never);
		animator.play(scenes.selected(face));
		vi.advanceTimersByTime(1000);
		expect(key.setImage).toHaveBeenCalledTimes(1);
		expect(key.setImage.mock.calls[0][0]).toMatch(/^data:image\/svg\+xml,/);
		expect(animator.scene?.name).toBe("selected");
	});

	it("redraws an animated scene at about 15 fps", () => {
		const key = fakeKey();
		const animator = new KeyAnimator(key as never);
		animator.play(scenes.querying(face));
		vi.advanceTimersByTime(1000);
		expect(key.setImage.mock.calls.length).toBeGreaterThanOrEqual(14);
		expect(key.setImage.mock.calls.length).toBeLessThanOrEqual(17);
		animator.dispose();
	});

	it("does not resend identical frames", () => {
		const key = fakeKey();
		const still: Scene = { name: "frozen", animated: true, draw: () => scenes.inactive(face).draw(0) };
		const animator = new KeyAnimator(key as never);
		animator.play(still);
		vi.advanceTimersByTime(1000);
		expect(key.setImage).toHaveBeenCalledTimes(1);
		animator.dispose();
	});

	it("hands a finished transition over to its next scene and stops the timer", () => {
		const key = fakeKey();
		const animator = new KeyAnimator(key as never);
		animator.play(scenes.activate(face));
		vi.advanceTimersByTime(950);
		expect(animator.scene?.name).toBe("selected");
		const calls = key.setImage.mock.calls.length;
		vi.advanceTimersByTime(2000);
		expect(key.setImage.mock.calls.length).toBe(calls);
	});

	it("skips over transitions that finished while no frame ran", () => {
		const key = fakeKey();
		const animator = new KeyAnimator(key as never);
		const chain = scenes.failed(face, scenes.restore(face));
		animator.play(chain);
		vi.setSystemTime(10_000); // both transitions are long over
		animator.redraw();
		expect(animator.scene?.name).toBe("selected");
		animator.dispose();
	});

	it("redraw resends the current frame", () => {
		const key = fakeKey();
		const animator = new KeyAnimator(key as never);
		animator.redraw(); // nothing to draw yet
		expect(key.setImage).not.toHaveBeenCalled();
		animator.play(scenes.inactive(face));
		animator.redraw();
		expect(key.setImage).toHaveBeenCalledTimes(2);
	});

	it("stops drawing after dispose", () => {
		const key = fakeKey();
		const animator = new KeyAnimator(key as never);
		animator.play(scenes.leaving(face));
		animator.dispose();
		const calls = key.setImage.mock.calls.length;
		vi.advanceTimersByTime(1000);
		expect(key.setImage.mock.calls.length).toBe(calls);
		expect(animator.scene).toBeUndefined();
	});

	it("ignores errors from a key that has gone away", async () => {
		const key = { setImage: vi.fn(async () => Promise.reject(new Error("gone"))) };
		const animator = new KeyAnimator(key as never);
		animator.play(scenes.selected(face));
		await vi.runAllTimersAsync();
		expect(key.setImage).toHaveBeenCalledTimes(1);
	});
});
