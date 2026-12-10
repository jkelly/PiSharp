// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): packages/ai/src/providers/images/register-builtins.ts.
// Ported to plain ESM for the PiSharp Node extension bridge (TypeScript types stripped mechanically; behaviour unchanged).
import { registerImagesApiProvider } from "../../images-api-registry.mjs";
let openRouterChatImagesProviderModulePromise;
let openRouterImagesProviderModulePromise;
function createLazyLoadErrorImages(model, error) {
    return {
        api: model.api,
        provider: model.provider,
        model: model.id,
        output: [],
        stopReason: "error",
        errorMessage: error instanceof Error ? error.message : String(error),
        timestamp: Date.now()
    };
}
function loadOpenRouterChatImagesProviderModule() {
    openRouterChatImagesProviderModulePromise ||= import("../../../ai-host/api.mjs").then((module)=>module);
    return openRouterChatImagesProviderModulePromise;
}
function loadOpenRouterImagesProviderModule() {
    openRouterImagesProviderModulePromise ||= import("../../../ai-host/api.mjs").then((module)=>module);
    return openRouterImagesProviderModulePromise;
}
export const generateChatImagesOpenRouter = async (model, context, options)=>{
    try {
        const module = await loadOpenRouterChatImagesProviderModule();
        return await module.generateImages(model, context, options);
    } catch (error) {
        return createLazyLoadErrorImages(model, error);
    }
};
export const generateImagesOpenRouter = async (model, context, options)=>{
    try {
        const module = await loadOpenRouterImagesProviderModule();
        return await module.generateImages(model, context, options);
    } catch (error) {
        return createLazyLoadErrorImages(model, error);
    }
};
export function registerBuiltInImagesApiProviders() {
    registerImagesApiProvider({
        api: "openrouter-chat-images",
        generateImages: generateChatImagesOpenRouter
    });
    registerImagesApiProvider({
        api: "openrouter-images",
        generateImages: generateImagesOpenRouter
    });
}
registerBuiltInImagesApiProviders();
