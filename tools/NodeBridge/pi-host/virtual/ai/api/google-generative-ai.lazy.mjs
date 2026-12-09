// Pi 867444aa64f64a5dd69efe74a620530fa5fd37ea (MIT): packages/ai/src/api/google-generative-ai.lazy.ts.
// Ported to plain ESM for the PiSharp Node extension bridge (TypeScript types stripped mechanically; behaviour unchanged).
import { lazyApi } from "./lazy.mjs";
export const googleGenerativeAIApi = ()=>lazyApi(()=>import("../../ai-host/api.mjs"));
