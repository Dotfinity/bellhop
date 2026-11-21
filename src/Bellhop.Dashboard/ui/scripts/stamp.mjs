// Records a hash of the front end's sources next to the build, so the .NET tests (DashboardAssetTests) can tell when
// dist/ was not rebuilt after a source change. The .NET side computes the same hash; change both together.
// Usage: node scripts/stamp.mjs [--check]
import { createHash } from "node:crypto";
import { readdirSync, readFileSync, statSync, writeFileSync } from "node:fs";
import { join, relative, sep } from "node:path";
import { fileURLToPath } from "node:url";

const root = fileURLToPath(new URL("..", import.meta.url));
const inputs = ["components.json", "index.html", "package-lock.json", "package.json", "tsconfig.json", "vite.config.ts", "public", "scripts", "src"];
const stampFile = join(root, "dist.sha256");

function files(path) {
  return statSync(path).isDirectory() ? readdirSync(path).flatMap((name) => files(join(path, name))) : [path];
}

const hash = createHash("sha256");
for (const file of inputs.flatMap((input) => files(join(root, input))).map((f) => relative(root, f).split(sep).join("/")).sort()) {
  // Line endings follow the checkout, so they are normalised to LF.
  hash.update(`${file}\n`);
  hash.update(readFileSync(join(root, file), "utf8").replaceAll("\r\n", "\n"));
  hash.update("\n");
}

const digest = `${hash.digest("hex")}\n`;
if (process.argv.includes("--check")) {
  if (readFileSync(stampFile, "utf8").replaceAll("\r\n", "\n") !== digest) {
    console.error("dist/ is stale: run npm ci and npm run build in src/Bellhop.Dashboard/ui.");
    process.exit(1);
  }
} else {
  writeFileSync(stampFile, digest);
}
