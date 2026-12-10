// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): packages/ai/src/api/openai-codex-responses.lazy.ts.
// Ported to plain ESM for the PiSharp Node extension bridge (TypeScript types stripped mechanically; behaviour unchanged).
import { lazyApi } from "./lazy.mjs";
export const openAICodexResponsesApi = ()=>lazyApi(()=>import("../../ai-host/api.mjs"));
