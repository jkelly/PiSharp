// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): packages/coding-agent/src/core/extensions/pi-ai-extension-view.ts.
// Ported to plain ESM for the PiSharp Node extension bridge (TypeScript types stripped mechanically; behaviour unchanged).
import { Type } from "./typebox.mjs";
export * from "./pi-ai.mjs";
export { Type };
export function StringEnum(values, options) {
    return Type.Unsafe({
        type: "string",
        enum: values,
        ...options?.description && {
            description: options.description
        },
        ...options?.default && {
            default: options.default
        }
    });
}
