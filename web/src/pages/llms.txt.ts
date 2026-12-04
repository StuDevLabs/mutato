// /llms.txt (https://llmstxt.org/): what Mutato is, the facts an agent needs first, and a
// link to the Markdown twin of every docs page, grouped as the sidebar groups them.

import type { APIRoute } from 'astro';
import { docsSidebar } from '../docs-sidebar.mjs';
import { docsInSidebarOrder, markdownPath } from '../lib/agent-markdown';

/** What each sidebar group is for, shown under its heading. Keyed by the group's label; a
 * group without a note (a renamed or new one) still gets its heading and page links. */
const groupNotes: Record<string, string> = {
  'Start here': 'What Mutato is, then installing it and getting a first score.',
  Guides:
    'How it works inside, every config key and flag, the optional test-side hooks, and driving it from an agent.',
};

export const GET: APIRoute = async ({ site }) => {
  const url = (path: string) => new URL(path, site).href;
  const pages = new Map((await docsInSidebarOrder()).map((entry) => [entry.id, entry]));

  const groups = docsSidebar.map((group) => {
    const notes = groupNotes[group.label];
    const links = group.items.map((item) => {
      const page = pages.get(item.slug)!;
      return `- [${page.data.title}](${url(markdownPath(page.id))}): ${page.data.description}`;
    });
    return [`## ${group.label}`, notes, links.join('\n')].filter(Boolean).join('\n\n');
  });

  const text = `# Mutato

> Mutato is a mutation-testing tool for .NET. It plants small deliberate bugs (mutants) in a project's code, reruns the tests that cover each one, and reports the survivors: mutants no test noticed, each one a place where the tests would not catch a real bug.

Facts an agent needs first:

- Install the .NET global tool with \`dotnet tool install -g dotnet-mutato\` (needs the .NET 10 SDK), or run it once with \`dnx dotnet-mutato\`. The command is \`mutato\`.
- \`mutato init\` picks the target and test projects and writes \`.mutato/config.json\`; \`mutato\` then runs. Without a config it discovers the project pair itself.
- Mutato has a built-in MCP server on stdio, \`mutato mcp\`. For Claude Code: \`claude mcp add mutato -- dnx --yes dotnet-mutato mcp\`. Its tools start a detached run, wait on it, list survivors, show one mutant, and recheck mutants after new tests. The same workflow exists as CLI commands (\`mutato run --detach\`, \`status\`, \`survivors\`, \`mutant\`, \`recheck\`, \`cancel\`); see "Agents and background runs".
- Runs take minutes to hours. Start narrow (\`--filter\`, \`--files\`, or the default of a detached run: the working tree's changes against the default branch), and wait rather than poll.
- A survivor is a signal, not an order to write a test: equivalent mutants can't be killed, and "untrusted" verdicts are not worth a test.
- \`.mutato/config.json\` has a JSON Schema at ${url('/schema/v1/config.json')}; point the file's \`$schema\` at it.
- Every docs page below is also served as Markdown at its URL with \`.md\` in place of the trailing slash (${url('/docs/getting-started/')} → ${url(markdownPath('docs/getting-started'))}). All of them in one file: ${url('/llms-full.txt')}.

${groups.join('\n\n')}

## Optional

- [Source and issues](https://github.com/StuDevLabs/mutato): the GitHub repository, for bugs and feature requests.
- [NuGet package](https://www.nuget.org/packages/dotnet-mutato): released versions of the \`dotnet-mutato\` tool.
- [Config JSON Schema](${url('/schema/v1/config.json')}): every \`.mutato/config.json\` key with its type and description.
`;
  return new Response(text, { headers: { 'Content-Type': 'text/plain; charset=utf-8' } });
};
