# Optional System Explorer renderer

This adapter alone owns LikeC4 Model Builder -> Graphviz WASM layout -> React.
It accepts authorized neutral pages and reports only selected canonical IDs.
It cannot navigate, edit resource dependencies or persist layouts. The neutral
Console table, inspection, logical Systems and JSON export do not need the island.

Rebuild the committed local module with Node 24 and the locked dependency graph:

```sh
npm ci
npm test
npm run build
node notices.mjs
```

`npm run build` checks TypeScript before creating `../wwwroot/system-explorer.js`.
A production React build is explicit because Vite library mode leaves NODE_ENV
to consumers by default. Shadow-root styles are embedded by ReactLikeC4; no global
library CSS or external fonts are injected. Runtime needs neither npm nor internet.

The current module is about 4.4 MB / 1.50 MB gzip including WASM. The Console
requests 80 nodes; the adapter rejects more than 100. Graphviz has a 20-second
layout deadline. Errors leave the neutral list/export available. Resource labels
are React text, not model expressions. IDs use collision-free UTF-8 hex mapping;
ordinal sorting preserves determinism for canonically equivalent Unicode text.

Dependencies and notices are recorded in package-lock.json and
THIRD_PARTY_NOTICES.txt. The generated module retains upstream license comments.
The adapter tests cover mapping, hostile names, layout, semantic immutability,
unknown endpoints and size/duplicate rejection. Real browser smoke additionally
checks selection, text escaping, no external requests and disposal.

Resource-focused mode keeps native rectangles and adds per-kind Tabler icons from
the product sprite. `pretest`/`prebuild` extract selected symbols into
`resource-icons.generated.ts`; no external icon request is needed. The Tabler
license is included in notices. Focused views highlight the root and use
left-to-right layout. Host theme updates need no relayout; localized viewport
controls use native XYFlow. These decorations never change semantic identities or
invent container/deployment boundaries.

The resource overview uses cards with local icons and orthogonal, solid
connectors. If the initial routing crosses or overlaps, up to two Graphviz
ordering alternatives are compared and the result with the fewest conflicts
is displayed. Dense maps open at a readable scale around the main resource when
the viewport allows it. Fit to view still frames the full map. The map emphasizes
relationships incident on the focused resource and shows other captions during interaction. The Console link list
continues to expose every caption. Layout and selection still use Graphviz and
LikeC4, and the detailed dependency renderer keeps its original presentation.

Explicit `externalService` evidence uses a neutral native browser shape with a
local cloud icon and dashed border. The declaring managed resource remains a
separate rectangle. The renderer consumes the already-sanitized origin; it never
scans configuration, resolves values or contacts that host.

Progressive arrivals reuse the current React/Graphviz mount. One active layout and
one latest pending request bound work; intermediate pending requests are coalesced.
The previously rendered graph remains until another layout commits. Disposal makes
old layouts unable to commit. Console windows stay at 80 nodes, so a large received
catalogue never bypasses the adapter's 100-node guard. Unchanged windows and
heartbeat-only frames do not invoke layout. Stream consistency belongs to the
application and client observation buffer, never to this renderer.
