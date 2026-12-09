// @ts-check
import { defineConfig } from 'astro/config';
import { satteri } from '@astrojs/markdown-satteri';
import starlight from '@astrojs/starlight';
import createPiSharpVersionPlugin from './src/plugins/satteri-pisharp-version.mjs';

// https://astro.build/config
export default defineConfig({
	site: 'https://pisharp.ai',
	markdown: {
		processor: satteri({
			mdastPlugins: [createPiSharpVersionPlugin()],
		}),
	},
	integrations: [
		starlight({
			title: 'PiSharp',
			description: 'An independent native .NET port of the Pi coding agent.',
			logo: { dark: './src/assets/mark-dark.svg', light: './src/assets/mark-light.svg', alt: 'PiSharp' },
			favicon: '/favicon.svg',
			social: [{ icon: 'github', label: 'GitHub', href: 'https://github.com/jkelly/PiSharp' }],
			editLink: { baseUrl: 'https://github.com/jkelly/PiSharp/edit/main/website/' },
			// The site uses system fonts, so there are no font packages to load.
			customCss: ['./src/styles/custom.css'],
			// Code blocks: VS Code's neutral themes on the site's own grey surfaces.
			expressiveCode: {
				themes: ['dark-plus', 'light-plus'],
				useStarlightUiThemeColors: true,
				styleOverrides: { borderRadius: '10px', codeBackground: 'var(--ps-surface)' },
			},
			components: {
				SiteTitle: './src/components/overrides/SiteTitle.astro',
				PageTitle: './src/components/overrides/PageTitle.astro',
				Footer: './src/components/overrides/Footer.astro',
			},
			sidebar: [
				{
					label: 'Get started',
					items: ['docs', 'docs/quickstart', 'docs/coming-from-pi', 'docs/versioning', 'docs/guides/gap-updates'],
				},
				{
					label: 'How PiSharp works',
					items: [
						'docs/how-it-works/overview',
						'docs/how-it-works/agent-loop',
						'docs/how-it-works/tools-and-execution',
						'docs/how-it-works/sessions-and-durability',
						'docs/how-it-works/workflows-and-teams',
						'docs/how-it-works/providers-media-remote',
					],
				},
				{
					label: 'Agent workflow patterns',
					items: [
						'docs/patterns',
						'docs/patterns/approvals-and-hitl',
						'docs/patterns/tool-errors-and-repairs',
						'docs/patterns/steering-and-interrupts',
						'docs/patterns/crash-recovery-and-idempotency',
						'docs/patterns/context-and-compaction',
						'docs/patterns/fan-out-and-orchestration',
						'docs/patterns/streaming-and-observability',
						'docs/patterns/testing-and-evals',
					],
				},
				{
					label: 'Samples & walkthroughs',
					items: [
						{ label: 'Browse all 115+ samples', link: '/samples/' },
						'docs/samples/overview',
						'docs/samples/persistent-task-manager',
						'docs/samples/incident-timeline-builder',
						'docs/samples/multimodal-receipt-and-studio',
						'docs/samples/hybrid-orders-workflow',
						'docs/samples/parallel-research-team',
						'docs/samples/durable-and-extensions',
					],
				},
				{
					label: 'Use PiSharp',
					items: [
						'docs/guides/providers',
						'docs/guides/llama-cpp',
						'docs/guides/interactive',
						'docs/guides/sessions',
						'docs/guides/codemode',
						'docs/guides/mcp',
						'docs/guides/durable',
						'docs/guides/desktop',
						'docs/guides/desktop-tools',
						'docs/guides/desktop-computer-use',
						'docs/guides/desktop-harnesses',
						'docs/guides/service-tiers',
						'docs/guides/media',
					],
				},
				{
					label: 'Extend',
					items: [
						'docs/extensions/node-bridge',
						'docs/extensions/build-an-extension',
						'docs/extensions/api',
						'docs/extensions/events',
						'docs/extensions/packages',
					],
				},
				{
					label: 'Embed',
					items: [
						'docs/embed/sdk',
						'docs/embed/chat',
						'docs/embed/extensions-ai',
						'docs/embed/agent',
						'docs/embed/coding-agent',
						'docs/embed/sessions',
						'docs/embed/tui',
						'docs/embed/extension-host',
						'docs/embed/rpc',
						'docs/embed/model-operations',
						'docs/embed/codemode',
						'docs/embed/durable',
						'docs/embed/chord',
						'docs/embed/durable-store',
						'docs/embed/env',
						'docs/embed/anthropic-threads',
						'docs/embed/telemetry',
						'docs/embed/media',
					],
				},
				{
					label: 'Custom agents',
					items: [
						'docs/custom-agents/overview',
						'docs/custom-agents/workflows',
						'docs/custom-agents/teams',
						'docs/custom-agents/tools',
						'docs/custom-agents/samples',
					],
				},
				{
					label: 'Reference',
					items: [
						'docs/reference/cli',
						'docs/reference/settings',
						'docs/reference/configuration',
						'docs/reference/environment',
						'docs/reference/tools',
						'docs/reference/rpc',
						'docs/reference/architecture',
						{ label: 'Implementation plans', link: 'https://github.com/jkelly/PiSharp/tree/main/docs/plans' },
					],
				},
				{
					label: 'Contribute',
					items: [
						'docs/contribute/build',
						'docs/contribute/testing',
						'docs/contribute/evaluations',
						'docs/contribute/porting',
						'docs/contribute/releasing',
						'docs/contribute/website',
					],
				},
				{
					label: 'Site',
					collapsed: true,
					items: [
						{ label: 'Home', link: '/' },
						{ label: 'Samples', link: '/samples/' },
						{ label: 'SDK', link: '/sdk/' },
						{ label: 'Extensions', link: '/extensions/' },
						{ label: 'Parity', link: '/parity/' },
						{ label: 'Changelog', link: '/changelog/' },
					],
				},
			],
		}),
	],
});
