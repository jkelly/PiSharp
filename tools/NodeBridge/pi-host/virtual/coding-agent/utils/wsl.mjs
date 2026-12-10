// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): packages/coding-agent/src/utils/wsl.ts.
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
