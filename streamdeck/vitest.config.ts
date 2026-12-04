import { defineConfig } from "vitest/config";

export default defineConfig({
	test: {
		include: ["test/**/*.test.ts"],
		environment: "node",
		reporters: ["default", "junit"],
		outputFile: { junit: "reports/junit.xml" },
		coverage: {
			provider: "v8",
			include: ["src/**/*.ts"],
			// plugin.ts only registers the action and connects to Stream Deck.
			exclude: ["src/plugin.ts"],
			reporter: ["text", "html", "lcov", "cobertura", "json-summary"],
			reportsDirectory: "reports/coverage",
			thresholds: { lines: 90, branches: 85, functions: 90, statements: 90 },
		},
	},
});
