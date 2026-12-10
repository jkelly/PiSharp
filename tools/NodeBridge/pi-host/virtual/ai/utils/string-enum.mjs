// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): packages/ai/src/utils/string-enum.ts.
// Ported to plain ESM for the PiSharp Node extension bridge (TypeScript types stripped mechanically; behaviour unchanged).
export function StringEnum(values, options) {
    return {
        type: "string",
        enum: values,
        ...options?.description && {
            description: options.description
        },
        ...options?.default && {
            default: options.default
        }
    };
}
