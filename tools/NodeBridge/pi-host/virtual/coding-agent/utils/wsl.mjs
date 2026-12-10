// Pi 867444aa64f64a5dd69efe74a620530fa5fd37ea (MIT): packages/coding-agent/src/utils/wsl.ts.
// Ported to plain ESM for the PiSharp Node extension bridge (TypeScript types stripped mechanically; behaviour unchanged).
import { readFileSync } from "node:fs";
export function isWSL(platform = process.platform, env = process.env) {
    if (platform !== "linux") {
        return false;
    }
    if (env.WSL_DISTRO_NAME || env.WSL_INTEROP || env.WSLENV) {
        return true;
    }
    try {
        const release = readFileSync("/proc/version", "utf-8");
        return /microsoft|wsl/i.test(release);
    } catch  {
        return false;
    }
}
