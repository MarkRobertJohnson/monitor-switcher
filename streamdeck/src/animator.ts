import type { KeyAction } from "@elgato/streamdeck";

import { renderKey, toDataUrl } from "./render.js";
import type { Scene } from "./scenes.js";

const FRAME_MS = 1000 / 15;

/**
 * Plays scenes on one key. Animated scenes are redrawn at 15 fps; identical frames are not re-sent, and the
 * timer stops as soon as the key settles on a static scene.
 */
export class KeyAnimator {
	#scene: Scene | undefined;
	#startedAt = 0;
	#timer: NodeJS.Timeout | undefined;
	#lastImage = "";

	constructor(private readonly key: KeyAction<any>) {}

	get scene(): Scene | undefined {
		return this.#scene;
	}

	play(scene: Scene): void {
		this.#scene = scene;
		this.#startedAt = Date.now();
		this.#frame();
		if (scene.animated && !this.#timer) this.#timer = setInterval(() => this.#frame(), FRAME_MS);
	}

	/** Forces the next frame to be sent, e.g. after the key reappears on a page. */
	redraw(): void {
		this.#lastImage = "";
		if (this.#scene) this.#frame();
	}

	dispose(): void {
		if (this.#timer) clearInterval(this.#timer);
		this.#timer = undefined;
		this.#scene = undefined;
	}

	#frame(): void {
		let scene = this.#scene;
		if (!scene) return;
		let t = Date.now() - this.#startedAt;
		while (scene.duration !== undefined && t >= scene.duration && scene.next) {
			this.#startedAt += scene.duration;
			t -= scene.duration;
			scene = this.#scene = scene.next();
		}
		const image = toDataUrl(renderKey(scene.draw(t)));
		if (image !== this.#lastImage) {
			this.#lastImage = image;
			this.key.setImage(image).catch(() => {
				// The key may have disappeared between frames; its willDisappear handler disposes this animator.
			});
		}
		if (!scene.animated && this.#timer) {
			clearInterval(this.#timer);
			this.#timer = undefined;
		}
	}
}
