// Builds the Stream Deck plugin: compiles ../native/MonitorInputSwitch.cs into the plugin's bin folder, then
// bundles src/plugin.ts into bin/plugin.js. `--watch` rebuilds the bundle on change and restarts the plugin.
import { execFileSync } from "node:child_process";
import { writeFileSync } from "node:fs";
import path from "node:path";
import { fileURLToPath } from "node:url";
import * as esbuild from "esbuild";

const root = path.dirname(fileURLToPath(import.meta.url));
const uuid = "com.monitorswitcher.input";
const bin = path.join(root, `${uuid}.sdPlugin`, "bin");
const watch = process.argv.includes("--watch");

execFileSync(
	"powershell.exe",
	[
		"-NoLogo",
		"-NoProfile",
		"-ExecutionPolicy",
		"Bypass",
		"-File",
		path.join(root, "..", "native", "build.ps1"),
		"-OutputPath",
		path.join(bin, "MonitorInputSwitch.exe"),
	],
	{ stdio: ["ignore", "ignore", "inherit"] },
);
writeFileSync(path.join(bin, "package.json"), '{ "type": "module" }\n');

const restart = {
	name: "restart-plugin",
	setup(build) {
		build.onEnd((result) => {
			if (!watch || result.errors.length) return;
			try {
				execFileSync(process.execPath, [path.join(root, "node_modules", "@elgato", "cli", "bin", "streamdeck.mjs"), "restart", uuid], {
					stdio: "inherit",
				});
			} catch {
				// Stream Deck may not be running.
			}
		});
	},
};

const options = {
	entryPoints: [path.join(root, "src", "plugin.ts")],
	outfile: path.join(bin, "plugin.js"),
	bundle: true,
	platform: "node",
	format: "esm",
	target: "node24",
	sourcemap: watch ? "inline" : false,
	minify: !watch,
	// The SDK's WebSocket dependency is CommonJS and requires Node built-ins, which an ESM bundle cannot do itself.
	banner: { js: 'import { createRequire as __createRequire } from "node:module"; const require = __createRequire(import.meta.url);' },
	logLevel: "info",
	plugins: [restart],
};

if (watch) await (await esbuild.context(options)).watch();
else await esbuild.build(options);
