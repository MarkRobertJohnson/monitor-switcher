/**
 * Draws a key as an SVG string from a small visual model. Everything is vector so the same drawing is crisp on
 * 72 px (Stream Deck MK.2) and 144 px (XL / +) keys. Stream Deck renders SVG with Qt's SVG Tiny renderer, so
 * this sticks to shapes, gradients, opacity and plain text (no filters, CSS or dominant-baseline).
 */

export type Badge = "check" | "cross" | "question" | "bang" | null;

export interface KeyVisual {
	background: string;
	/** Radial glow behind the ring. */
	glow?: { color: string; opacity: number };
	/** Port name at the top, e.g. "HDMI 1". */
	port: string;
	portColor: string;
	/** User label at the bottom, e.g. "Laptop". */
	label: string;
	labelColor: string;
	/** Ring around the monitor glyph. Track is the faint full circle, arc is drawn from `from` to `to` (0..1, clockwise from 12 o'clock). */
	ringTrack: string;
	arc?: { from: number; to: number; color: string; opacity?: number };
	/** Expanding pulse ring, radius scale 1 = ring radius. */
	pulse?: { scale: number; color: string; opacity: number };
	/** Monitor glyph colours; screenFill fills the glyph's screen. */
	glyph: string;
	glyphOpacity: number;
	screenFill?: { color: string; opacity: number };
	badge: Badge;
	badgeColor: string;
	badgeScale?: number;
	/** Horizontal offset of the whole drawing, for shake effects. */
	offsetX?: number;
	/** White overlay for flash effects. */
	flash?: number;
}

const SIZE = 144;
const CX = 72;
const CY = 80;
const RING_RADIUS = 28;
const RING_WIDTH = 7;

const escapeXml = (text: string): string =>
	text.replace(/[<>&"']/g, (c) => ({ "<": "&lt;", ">": "&gt;", "&": "&amp;", '"': "&quot;", "'": "&apos;" })[c] ?? c);

const fixed = (n: number): string => (Math.round(n * 100) / 100).toString();

export function arcPath(from: number, to: number, radius: number): string {
	const span = Math.max(0, Math.min(1, to - from));
	if (span <= 0.0005) return "";
	if (span >= 0.9995) {
		// A full circle cannot be one arc command; draw two halves.
		return `M ${fixed(CX)} ${fixed(CY - radius)} A ${radius} ${radius} 0 1 1 ${fixed(CX)} ${fixed(CY + radius)} A ${radius} ${radius} 0 1 1 ${fixed(CX)} ${fixed(CY - radius)}`;
	}
	const point = (fraction: number): [number, number] => {
		const angle = fraction * Math.PI * 2 - Math.PI / 2;
		return [CX + radius * Math.cos(angle), CY + radius * Math.sin(angle)];
	};
	const [x1, y1] = point(from);
	const [x2, y2] = point(from + span);
	const large = span > 0.5 ? 1 : 0;
	return `M ${fixed(x1)} ${fixed(y1)} A ${radius} ${radius} 0 ${large} 1 ${fixed(x2)} ${fixed(y2)}`;
}

function badgeShape(badge: Badge, color: string, scale: number): string {
	if (!badge || scale <= 0) return "";
	// Badges sit on the glyph's screen (centre CX, CY - 3).
	const transform = `translate(${CX} ${CY - 3}) scale(${fixed(scale)})`;
	const stroke = `stroke="${color}" stroke-width="4.5" stroke-linecap="round" stroke-linejoin="round" fill="none"`;
	switch (badge) {
		case "check":
			return `<g transform="${transform}"><path d="M -8 0 L -2.5 5.5 L 8.5 -5.5" ${stroke}/></g>`;
		case "cross":
			return `<g transform="${transform}"><path d="M -6.5 -6.5 L 6.5 6.5 M 6.5 -6.5 L -6.5 6.5" ${stroke}/></g>`;
		case "bang":
			return `<g transform="${transform}"><path d="M 0 -7.5 L 0 2" ${stroke}/><circle cx="0" cy="7.5" r="2.6" fill="${color}"/></g>`;
		case "question":
			return `<g transform="${transform}"><path d="M -5 -4 Q -5 -9 0 -9 Q 5.5 -9 5.5 -4.5 Q 5.5 -1 0 1 L 0 3" ${stroke}/><circle cx="0" cy="8.5" r="2.6" fill="${color}"/></g>`;
	}
}

export function renderKey(v: KeyVisual): string {
	const parts: string[] = [];
	parts.push(`<svg xmlns="http://www.w3.org/2000/svg" width="${SIZE}" height="${SIZE}" viewBox="0 0 ${SIZE} ${SIZE}">`);
	parts.push(
		`<defs><radialGradient id="glow" cx="${CX}" cy="${CY}" r="64" gradientUnits="userSpaceOnUse">` +
			`<stop offset="0" stop-color="${v.glow?.color ?? v.background}" stop-opacity="${fixed(v.glow?.opacity ?? 0)}"/>` +
			`<stop offset="1" stop-color="${v.glow?.color ?? v.background}" stop-opacity="0"/></radialGradient></defs>`,
	);
	parts.push(`<rect width="${SIZE}" height="${SIZE}" fill="${v.background}"/>`);
	if (v.glow && v.glow.opacity > 0) parts.push(`<rect width="${SIZE}" height="${SIZE}" fill="url(#glow)"/>`);

	parts.push(`<g transform="translate(${fixed(v.offsetX ?? 0)} 0)">`);

	// Port name.
	parts.push(
		`<text x="${CX}" y="34" text-anchor="middle" font-family="Segoe UI, Arial, sans-serif" font-size="25" font-weight="bold" fill="${v.portColor}">${escapeXml(v.port)}</text>`,
	);

	// Pulse, ring track and arc.
	if (v.pulse && v.pulse.opacity > 0) {
		parts.push(
			`<circle cx="${CX}" cy="${CY}" r="${fixed(RING_RADIUS * v.pulse.scale)}" fill="none" stroke="${v.pulse.color}" stroke-width="4" stroke-opacity="${fixed(v.pulse.opacity)}"/>`,
		);
	}
	parts.push(`<circle cx="${CX}" cy="${CY}" r="${RING_RADIUS}" fill="none" stroke="${v.ringTrack}" stroke-width="${RING_WIDTH}"/>`);
	if (v.arc) {
		const d = arcPath(v.arc.from, v.arc.to, RING_RADIUS);
		if (d) {
			parts.push(
				`<path d="${d}" fill="none" stroke="${v.arc.color}" stroke-width="${RING_WIDTH}" stroke-linecap="round" stroke-opacity="${fixed(v.arc.opacity ?? 1)}"/>`,
			);
		}
	}

	// Monitor glyph: screen, neck and foot.
	parts.push(`<g opacity="${fixed(v.glyphOpacity)}">`);
	if (v.screenFill && v.screenFill.opacity > 0) {
		parts.push(`<rect x="${CX - 15}" y="${CY - 13}" width="30" height="20" rx="3" fill="${v.screenFill.color}" fill-opacity="${fixed(v.screenFill.opacity)}"/>`);
	}
	parts.push(`<rect x="${CX - 15}" y="${CY - 13}" width="30" height="20" rx="3" fill="none" stroke="${v.glyph}" stroke-width="2.5"/>`);
	parts.push(`<path d="M ${CX} ${CY + 7} L ${CX} ${CY + 12} M ${CX - 7} ${CY + 13} L ${CX + 7} ${CY + 13}" stroke="${v.glyph}" stroke-width="2.5" stroke-linecap="round"/>`);
	parts.push(`</g>`);
	parts.push(badgeShape(v.badge, v.badgeColor, v.badgeScale ?? 1));

	// Label.
	if (v.label) {
		const size = v.label.length > 9 ? 18 : 22;
		parts.push(
			`<text x="${CX}" y="136" text-anchor="middle" font-family="Segoe UI, Arial, sans-serif" font-size="${size}" font-weight="bold" fill="${v.labelColor}">${escapeXml(v.label)}</text>`,
		);
	}
	parts.push(`</g>`);

	if (v.flash && v.flash > 0) parts.push(`<rect width="${SIZE}" height="${SIZE}" fill="#ffffff" fill-opacity="${fixed(v.flash)}"/>`);
	parts.push(`</svg>`);
	return parts.join("");
}

export const toDataUrl = (svg: string): string => `data:image/svg+xml,${encodeURIComponent(svg)}`;
