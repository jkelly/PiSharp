// Pi 1a6ac0bd5f435e21e35f1f9314ac24765664820d (MIT): packages/ai/src/auth/helpers.ts.
// Ported to plain ESM for the PiSharp Node extension bridge (TypeScript types stripped mechanically; behaviour unchanged).
export function envApiKeyAuth(name, envVars) {
    return {
        name,
        login: async (interaction)=>{
            interaction.signal.throwIfAborted();
            const key = await interaction.prompt({
                type: "secret",
                message: `Enter ${name}`
            });
            interaction.signal.throwIfAborted();
            return {
                type: "api_key",
                key
            };
        },
        resolve: async ({ ctx, credential, signal })=>{
            signal.throwIfAborted();
            if (credential?.key) {
                return {
                    auth: {
                        apiKey: credential.key
                    },
                    env: credential.env,
                    source: "stored credential"
                };
            }
            for (const envVar of envVars){
                const value = await ctx.env(envVar);
                signal.throwIfAborted();
                if (value) return {
                    auth: {
                        apiKey: value
                    },
                    source: envVar
                };
            }
            return undefined;
        }
    };
}
export function lazyOAuth(input) {
    let promise;
    const loaded = ()=>{
        promise ??= input.load();
        return promise;
    };
    return {
        name: input.name,
        isSubscription: input.isSubscription,
        loginLabel: input.loginLabel,
        signedInLabel: input.signedInLabel,
        login: async (interaction, options)=>(await loaded()).login(interaction, options),
        refresh: async (credential, signal)=>(await loaded()).refresh(credential, signal),
        toAuth: async (credential)=>(await loaded()).toAuth(credential)
    };
}
