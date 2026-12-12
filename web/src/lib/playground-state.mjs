// @ts-check
// Shareable playground state codec (compressed URL hash), curated C# presets, and GitHub issue
// triage link/markdown builders. Pure ES module using Web-standard CompressionStream so it runs
// identically in the browser and in Node unit tests.

export const DEFAULT_OPTIONS = Object.freeze({
  gated: /** @type {string[]} */ ([]),
  numericLiterals: false,
  dataDetail: false,
  guards: true,
  awaitGuard: true,
  typeInitBrackets: true,
  backstop: true,
  nullable: true,
  ignoreMethods: /** @type {string[]} */ ([]),
});

/**
 * @typedef {object} PlaygroundOptions
 * @property {string[]} gated
 * @property {boolean} numericLiterals
 * @property {boolean} dataDetail
 * @property {boolean} guards
 * @property {boolean} awaitGuard
 * @property {boolean} typeInitBrackets
 * @property {boolean} backstop
 * @property {boolean} nullable
 * @property {string[]} ignoreMethods
 */

/**
 * @typedef {object} PlaygroundState
 * @property {string} code
 * @property {PlaygroundOptions} options
 * @property {'mutants' | 'rewritten'} view
 * @property {string} expected
 * @property {string} title
 * @property {number | null} selectedMutantId
 */

export const PRESETS = [
  {
    id: 'tour',
    label: 'Quick tour — Order pricing',
    code: `public sealed class PriceCalculator
{
    public decimal CalculateTotal(IReadOnlyList<decimal> prices, bool isVip, string? coupon)
    {
        if (prices.Count == 0)
            return 0m;

        var subtotal = prices.Sum();
        var discount = 0m;

        if (isVip && subtotal >= 100m)
            discount += subtotal * 0.15m;

        if (!string.IsNullOrEmpty(coupon) && coupon.StartsWith("SAVE"))
            discount += 10m;

        var total = subtotal - discount;
        return total > 0m ? total : 0m;
    }
}
`,
  },
  {
    id: 'patterns',
    label: 'Patterns & nullability',
    code: `public enum AccountKind { Free, Pro, Enterprise }

public sealed record Account(AccountKind Kind, int Seats, bool IsSuspended);

public static class AccessPolicy
{
    public static bool CanInvite(Account? account, int pendingInvites)
    {
        if (account is null || account.IsSuspended)
            return false;

        if (account.Kind is AccountKind.Free)
            return false;

        var limit = account.Kind switch
        {
            AccountKind.Pro => 10,
            AccountKind.Enterprise => 100,
            _ => 0,
        };

        return account.Seats + pendingInvites <= limit;
    }
}
`,
  },
  {
    id: 'linq-strings',
    label: 'LINQ & string methods',
    code: `public sealed class UserDirectory
{
    public IReadOnlyList<string> FindActiveAdmins(IEnumerable<User> users, string prefix)
    {
        return users
            .Where(u => u.Active && u.Role.Equals("admin", StringComparison.OrdinalIgnoreCase))
            .Where(u => u.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .OrderBy(u => u.Name)
            .Select(u => u.Name.Trim())
            .ToList();
    }

    public bool HasAnyActive(IEnumerable<User> users) => users.Any(u => u.Active);

    public User? FirstMatch(IEnumerable<User> users, string name) =>
        users.FirstOrDefault(u => u.Name.Contains(name, StringComparison.Ordinal));
}

public sealed record User(string Name, string Role, bool Active);
`,
  },
  {
    id: 'loops-async',
    label: 'Loops, async & guards',
    code: `public sealed class RetryRunner
{
    public async Task<int> RunAsync(Func<CancellationToken, Task<int>> action, int maxAttempts, CancellationToken ct)
    {
        if (maxAttempts <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxAttempts));

        var attempts = 0;
        var sum = 0;

        while (attempts < maxAttempts)
        {
            attempts++;
            var value = await action(ct);
            if (value > 0)
                sum += value;
        }

        return sum;
    }
}
`,
  },
  {
    id: 'blank',
    label: 'Minimal repro template',
    code: `public class Repro
{
    public int Compute(int x)
    {
        return x + 1;
    }
}
`,
  },
];

/** @param {Partial<PlaygroundOptions> | undefined} raw @returns {PlaygroundOptions} */
export function normalizeOptions(raw) {
  const o = raw && typeof raw === 'object' ? raw : {};
  return {
    gated: Array.isArray(o.gated) ? o.gated.filter((x) => typeof x === 'string' && x.length > 0).sort() : [],
    numericLiterals: typeof o.numericLiterals === 'boolean' ? o.numericLiterals : DEFAULT_OPTIONS.numericLiterals,
    dataDetail: typeof o.dataDetail === 'boolean' ? o.dataDetail : DEFAULT_OPTIONS.dataDetail,
    guards: typeof o.guards === 'boolean' ? o.guards : DEFAULT_OPTIONS.guards,
    awaitGuard: typeof o.awaitGuard === 'boolean' ? o.awaitGuard : DEFAULT_OPTIONS.awaitGuard,
    typeInitBrackets:
      typeof o.typeInitBrackets === 'boolean' ? o.typeInitBrackets : DEFAULT_OPTIONS.typeInitBrackets,
    backstop: typeof o.backstop === 'boolean' ? o.backstop : DEFAULT_OPTIONS.backstop,
    nullable: typeof o.nullable === 'boolean' ? o.nullable : DEFAULT_OPTIONS.nullable,
    ignoreMethods: Array.isArray(o.ignoreMethods)
      ? o.ignoreMethods.filter((x) => typeof x === 'string' && x.trim().length > 0).map((x) => x.trim())
      : [],
  };
}

/** @param {Uint8Array} bytes */
function toBase64Url(bytes) {
  let binary = '';
  for (let i = 0; i < bytes.length; i++) {
    binary += String.fromCharCode(bytes[i]);
  }
  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/g, '');
}

/** @param {string} str */
function fromBase64Url(str) {
  const padded = str.replace(/-/g, '+').replace(/_/g, '/') + '='.repeat((4 - (str.length % 4)) % 4);
  const binary = atob(padded);
  const bytes = new Uint8Array(binary.length);
  for (let i = 0; i < binary.length; i++) {
    bytes[i] = binary.charCodeAt(i);
  }
  return bytes;
}

/** @param {Uint8Array} bytes */
async function deflateRaw(bytes) {
  const stream = new Blob([bytes]).stream().pipeThrough(new CompressionStream('deflate-raw'));
  return new Uint8Array(await new Response(stream).arrayBuffer());
}

/** @param {Uint8Array} bytes */
async function inflateRaw(bytes) {
  const stream = new Blob([bytes]).stream().pipeThrough(new DecompressionStream('deflate-raw'));
  return new Uint8Array(await new Response(stream).arrayBuffer());
}

/**
 * Encodes playground state into a compact URL hash (`#v1=...`).
 * Only non-default options and non-empty fields are serialized so shared links stay concise.
 * @param {Partial<PlaygroundState>} input
 * @returns {Promise<string>}
 */
export async function encodePlaygroundHash(input) {
  const opts = normalizeOptions(input.options);
  /** @type {Record<string, unknown>} */
  const diffOpts = {};
  if (opts.gated.length > 0) diffOpts.gated = opts.gated;
  if (opts.numericLiterals !== DEFAULT_OPTIONS.numericLiterals) diffOpts.numericLiterals = opts.numericLiterals;
  if (opts.dataDetail !== DEFAULT_OPTIONS.dataDetail) diffOpts.dataDetail = opts.dataDetail;
  if (opts.guards !== DEFAULT_OPTIONS.guards) diffOpts.guards = opts.guards;
  if (opts.awaitGuard !== DEFAULT_OPTIONS.awaitGuard) diffOpts.awaitGuard = opts.awaitGuard;
  if (opts.typeInitBrackets !== DEFAULT_OPTIONS.typeInitBrackets) diffOpts.typeInitBrackets = opts.typeInitBrackets;
  if (opts.backstop !== DEFAULT_OPTIONS.backstop) diffOpts.backstop = opts.backstop;
  if (opts.nullable !== DEFAULT_OPTIONS.nullable) diffOpts.nullable = opts.nullable;
  if (opts.ignoreMethods.length > 0) diffOpts.ignoreMethods = opts.ignoreMethods;

  /** @type {Record<string, unknown>} */
  const payload = { c: input.code ?? '' };
  if (Object.keys(diffOpts).length > 0) payload.o = diffOpts;
  if (input.view === 'rewritten') payload.v = 'rewritten';
  if (input.expected && input.expected.trim().length > 0) payload.e = input.expected;
  if (input.title && input.title.trim().length > 0) payload.t = input.title;
  if (typeof input.selectedMutantId === 'number' && input.selectedMutantId > 0) payload.m = input.selectedMutantId;

  const rawBytes = new TextEncoder().encode(JSON.stringify(payload));
  if (typeof CompressionStream === 'function') {
    const compressed = await deflateRaw(rawBytes);
    return `#v1=${toBase64Url(compressed)}`;
  }
  return `#v1u=${toBase64Url(rawBytes)}`;
}

/**
 * Decodes a `#v1=...` or `#v1u=...` URL hash into playground state, or returns null when absent/invalid.
 * @param {string} hash
 * @returns {Promise<PlaygroundState | null>}
 */
export async function decodePlaygroundHash(hash) {
  if (!hash || typeof hash !== 'string') return null;
  const trimmed = hash.startsWith('#') ? hash.slice(1) : hash;

  let jsonBytes;
  try {
    if (trimmed.startsWith('v1=')) {
      const compressed = fromBase64Url(trimmed.slice(3));
      jsonBytes = await inflateRaw(compressed);
    } else if (trimmed.startsWith('v1u=')) {
      jsonBytes = fromBase64Url(trimmed.slice(4));
    } else {
      return null;
    }

    const data = JSON.parse(new TextDecoder().decode(jsonBytes));
    if (!data || typeof data !== 'object' || typeof data.c !== 'string') {
      return null;
    }

    return {
      code: data.c,
      options: normalizeOptions(data.o),
      view: data.v === 'rewritten' ? 'rewritten' : 'mutants',
      expected: typeof data.e === 'string' ? data.e : '',
      title: typeof data.t === 'string' ? data.t : '',
      selectedMutantId: typeof data.m === 'number' && data.m > 0 ? data.m : null,
    };
  } catch {
    return null;
  }
}

/**
 * Formats non-default options as Mutato CLI-style flags for display and issue reports.
 * @param {PlaygroundOptions} options
 * @returns {string[]}
 */
export function formatOptionFlags(options) {
  const opts = normalizeOptions(options);
  /** @type {string[]} */
  const flags = [];
  for (const op of opts.gated) flags.push(`--${op}`);
  if (opts.numericLiterals) flags.push('--numeric-literals');
  if (opts.dataDetail) flags.push('--data-detail');
  if (!opts.guards) flags.push('--no-guards');
  if (!opts.awaitGuard) flags.push('--no-await-guard');
  if (!opts.typeInitBrackets) flags.push('--no-type-init-brackets');
  if (!opts.backstop) flags.push('--no-backstop');
  if (!opts.nullable) flags.push('nullable=disable');
  if (opts.ignoreMethods.length > 0) flags.push(`--ignore-methods ${opts.ignoreMethods.join(',')}`);
  return flags;
}

/**
 * Builds a concise Markdown summary of what Mutato actually produced for triage / GitHub issues.
 * @param {{
 *   shareUrl: string,
 *   title?: string,
 *   expected?: string,
 *   code: string,
 *   options: PlaygroundOptions,
 *   result: any | null,
 * }} args
 */
export function formatTriageMarkdown({ shareUrl, title, expected, code, options, result }) {
  const flags = formatOptionFlags(options);
  const lines = [];

  lines.push(`**Playground link:** ${shareUrl}`);
  if (result?.mutatoVersion) {
    lines.push(`**Mutato version:** ${result.mutatoVersion} (WASM playground)`);
  }
  lines.push(`**Options:** ${flags.length > 0 ? flags.map((f) => `\`${f}\``).join(' ') : 'defaults'}`);
  lines.push('');

  lines.push('### Expected');
  lines.push(expected && expected.trim().length > 0 ? expected.trim() : '_Describe the mutant(s) or rewritten C# you expected._');
  lines.push('');

  lines.push('### Actual (Got)');
  if (!result) {
    lines.push('_No result computed yet._');
  } else {
    const errors = (result.diagnostics ?? []).filter((/** @type {any} */ d) => d.severity === 'error');
    const mutants = result.mutants ?? [];
    lines.push(
      `- **Mutants injected:** ${mutants.length}` +
        (result.recovery?.backstopDropped ? ` (${result.recovery.backstopDropped} dropped by backstop)` : '') +
        (errors.length > 0 ? ` · ${errors.length} compile error(s)` : ''),
    );

    if (errors.length > 0) {
      lines.push('');
      lines.push('Compiler errors:');
      for (const d of errors.slice(0, 10)) {
        lines.push(`- \`${d.id}\` (L${d.startLine}:${d.startColumn}): ${d.message}`);
      }
    }

    if (mutants.length > 0) {
      lines.push('');
      lines.push('| # | Line | Category | Mutation | Replacement |');
      lines.push('|---:|---:|---|---|---|');
      for (const m of mutants.slice(0, 40)) {
        const sym = escapeCell(m.symbol);
        const rep = m.replacement === '' ? '_(removed)_' : escapeCell(m.replacement);
        lines.push(`| ${m.id} | L${m.startLine} | ${escapeCell(m.category)} | \`${sym}\` | ${rep === '_(removed)_' ? rep : `\`${rep}\``} |`);
      }
      if (mutants.length > 40) {
        lines.push(`_…and ${mutants.length - 40} more mutant(s) — open the playground link for the full list._`);
      }
    }
  }

  lines.push('');
  lines.push('### Snippet');
  lines.push('```csharp');
  lines.push(code.trimEnd());
  lines.push('```');

  return lines.join('\n');
}

/** @param {string} s */
function escapeCell(s) {
  return String(s).replace(/\|/g, '\\|').replace(/\r?\n/g, ' ');
}

/**
 * Builds a pre-filled GitHub new-issue URL for StuDevLabs/mutato.
 * Keeps the URL safely under GitHub's query-length cap while always preserving the playground link.
 * @param {{
 *   shareUrl: string,
 *   title?: string,
 *   expected?: string,
 *   code: string,
 *   options: PlaygroundOptions,
 *   result: any | null,
 * }} args
 */
export function buildGitHubIssueUrl(args) {
  const base = 'https://github.com/StuDevLabs/mutato/issues/new';
  const issueTitle = args.title && args.title.trim().length > 0 ? args.title.trim() : 'Unexpected mutation in C# snippet';
  let body = formatTriageMarkdown(args);

  const MAX_BODY = 6000;
  if (body.length > MAX_BODY) {
    body = body.slice(0, MAX_BODY) + '\n\n_(Truncated for URL length — open the playground link above for the full repro.)_';
  }

  const params = new URLSearchParams({ title: issueTitle, body });
  return `${base}?${params.toString()}`;
}
