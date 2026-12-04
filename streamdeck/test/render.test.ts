import { describe, expect, it } from "vitest";

import { arcPath, type KeyVisual, renderKey, toDataUrl } from "../src/render.js";

const visual = (overrides: Partial<KeyVisual> = {}): KeyVisual => ({
	background: "#121419",
	port: "HDMI 1",
	portColor: "#ffffff",
	label: "PC",
	labelColor: "#22c55e",
	ringTrack: "#252a33",
	glyph: "#22c55e",
	glyphOpacity: 1,
	badge: null,
	badgeColor: "#ffffff",
	...overrides,
});

describe("arcPath", () => {
	it("draws nothing for an empty arc", () => {
		expect(arcPath(0.3, 0.3, 28)).toBe("");
		expect(arcPath(0.5, 0.2, 28)).toBe("");
	});

	it("draws a full circle as two half arcs", () => {
		const d = arcPath(0, 1, 28);
		expect(d.match(/A /g)).toHaveLength(2);
		expect(d.startsWith("M 72 52")).toBe(true);
	});

	it("starts at 12 o'clock and sets the large-arc flag past half", () => {
		expect(arcPath(0, 0.25, 28)).toBe("M 72 52 A 28 28 0 0 1 100 80");
		expect(arcPath(0, 0.75, 28)).toContain(" 0 1 1 ");
	});

	it("clamps spans longer than a circle", () => {
		expect(arcPath(-1, 3, 28)).toBe(arcPath(0, 1, 28));
	});
});

describe("renderKey", () => {
	it("produces a 144 px SVG with the port and label", () => {
		const svg = renderKey(visual());
		expect(svg.startsWith('<svg xmlns="http://www.w3.org/2000/svg" width="144" height="144"')).toBe(true);
		expect(svg.endsWith("</svg>")).toBe(true);
		expect(svg).toContain(">HDMI 1</text>");
		expect(svg).toContain(">PC</text>");
	});

	it("escapes text", () => {
		const svg = renderKey(visual({ label: `<a&b>"'` }));
		expect(svg).toContain("&lt;a&amp;b&gt;&quot;&apos;");
		expect(svg).not.toContain("<a&b>");
	});

	it("omits optional layers that are not set", () => {
		const svg = renderKey(visual({ label: "" }));
		expect(svg).not.toContain('fill="url(#glow)"');
		expect(svg).not.toContain("<path d=\"M 72 52");
		expect(svg).not.toContain('fill="#ffffff" fill-opacity');
		expect(svg.match(/<text/g)).toHaveLength(1);
	});

	it("draws glow, arc, pulse, screen fill, shake and flash when set", () => {
		const svg = renderKey(
			visual({
				glow: { color: "#22c55e", opacity: 0.35 },
				arc: { from: 0, to: 0.5, color: "#38bdf8", opacity: 0.5 },
				pulse: { scale: 1.5, color: "#22c55e", opacity: 0.4 },
				screenFill: { color: "#22c55e", opacity: 0.25 },
				offsetX: 3.456,
				flash: 0.5,
			}),
		);
		expect(svg).toContain('fill="url(#glow)"');
		expect(svg).toContain('stroke="#38bdf8"');
		expect(svg).toContain('stroke-opacity="0.5"');
		expect(svg).toContain('r="42"');
		expect(svg).toContain('fill-opacity="0.25"');
		expect(svg).toContain('translate(3.46 0)');
		expect(svg).toContain('fill="#ffffff" fill-opacity="0.5"');
	});

	it.each(["check", "cross", "bang", "question"] as const)("draws the %s badge", (badge) => {
		const svg = renderKey(visual({ badge, badgeScale: 0.5 }));
		expect(svg).toContain("scale(0.5)");
	});

	it("hides a badge scaled to zero", () => {
		expect(renderKey(visual({ badge: "check", badgeScale: 0 }))).not.toContain("scale(");
	});

	it("uses a smaller font for long labels", () => {
		expect(renderKey(visual({ label: "Workstation" }))).toContain('font-size="18"');
		expect(renderKey(visual({ label: "PC" }))).toContain('font-size="22"');
	});
});

describe("toDataUrl", () => {
	it("URL-encodes the SVG", () => {
		expect(toDataUrl('<svg a="#1"/>')).toBe("data:image/svg+xml,%3Csvg%20a%3D%22%231%22%2F%3E");
	});
});
