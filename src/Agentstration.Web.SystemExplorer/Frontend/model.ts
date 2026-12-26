import { Builder } from '@likec4/core/builder';
import type { ThemeColor } from '@likec4/core/types';
import {resourceIcon} from './resource-icons';
export interface GraphNode { id:string; identity:{kind:string; name:string;resourceUid?:string}; displayName?:string|null; partKind?:string|null; state:string;
 evidence?:{generation?:number|null;publication?:string|null}|null;
 externalService?:{origin:string;inputId:string}|null;
 deployment?:{deploymentUid:string;configurationId:string;agentUid:string;revisionUid:string;revisionName:string;agentVersion:number;definitionHash:string;environment:string;targetId:string;targetName:string;targetKind:string;runtime:string;recordedAt:string}|null }
export interface GraphRelation { source:string; target:string; kind:string }
export interface GraphPage {nodes:GraphNode[]; relations:GraphRelation[]}
const overviewColors: Readonly<Record<string, ThemeColor>> = {
  Flow: 'indigo',
  Knowledge: 'secondary',
  KnowledgeVersion: 'secondary',
  DataSource: 'green',
  Store: 'blue',
  StoreProfileVersion: 'blue',
  Storage: 'slate'
};
const overviewCardStyle = { size: 'sm', padding: 'sm', iconPosition: 'left', iconSize: 'sm' } as const;
// LikeC4 uses the same element palette in both schemes. The two text tones
// cover titles and descriptions (including supervision notes) respectively.
const resourceBlue = { elements: { fill: '#2563eb', hiContrast: '#ffffff', loContrast: '#eff6ff' } } as const;
const resourceColors = {
  primary: resourceBlue,
  blue: resourceBlue,
  sky: { elements: { fill: '#007799', hiContrast: '#ffffff', loContrast: '#f0f9ff' } },
  // The native browser shape mixes the stroke into its frame.
  gray: { elements: { fill: '#282828', stroke: '#888888' } }
} as const;

// User names never enter LikeC4 expressions; the identity mapping is collision-free.
export function rendererId(id:string):string { return 'n'+Array.from(new TextEncoder().encode(id),n=>n.toString(16).padStart(2,'0')).join(''); }
function graphText(value: string, limit: number): string {
  return value.replace(/[\x00-\x1f]/g, ' ').slice(0, limit);
}

export function buildModel(page:GraphPage, labels:Record<string,string> = {}, overlayNotes:Record<string,string> = {}, options?:{mode:string;root?:string|null}) {
  if(page.nodes.length>100) throw new Error('explorer_page_limit');
  const overview=options?.mode==='overview';
  const resourceView=options?.mode==='resource'||overview;
  const ids=new Map<string,string>();
  let builder:Builder.Any=Builder.specification({elements:{resource:{}}}) as unknown as Builder.Any;
  for (const node of [...page.nodes].sort((a, b) => a.id < b.id ? -1 : a.id > b.id ? 1 : 0)) {
    const id = rendererId(node.id);
    if (ids.has(id)) throw new Error('explorer_duplicate_identity');
    ids.set(id, node.id);

    const kind = node.externalService ? 'ExternalService' : node.partKind ?? node.identity.kind;
    const title = graphText(node.displayName ?? node.identity.name, 200);
    const description = [
      labels['kind:' + kind] ?? (node.externalService ? 'External service' : kind),
      node.externalService && !overview && graphText(node.externalService.origin, 300),
      Object.hasOwn(overlayNotes, node.id) && typeof overlayNotes[node.id] === 'string'
        && graphText(overlayNotes[node.id], 300)
    ].filter(Boolean).join('\n');

    let appearance = {};
    if (node.externalService) {
      appearance = {
        icon: resourceIcon(kind),
        shape: 'browser',
        color: 'gray',
        style: overview ? { ...overviewCardStyle, border: 'dashed' } : { border: 'dashed', iconPosition: 'top', iconSize: 'sm' }
      };
    } else if (resourceView) {
      const overviewColor = Object.hasOwn(overviewColors, kind) ? overviewColors[kind] : 'slate';
      const color = overview ? overviewColor : 'blue';
      const remote = overview && kind === 'ConnectedService';
      appearance = {
        icon: resourceIcon(kind),
        shape: remote ? 'browser' : 'rectangle',
        color: node.id === options?.root ? 'sky' : color,
        style: overview ? { ...overviewCardStyle, ...(remote && { border: 'dashed' }) }
          : { iconPosition: 'top', iconSize: 'sm' }
      };
    }
    builder = builder.model(({ resource }, _) => _(
      (resource as (id: string, props: { title: string; description: string }) => ReturnType<typeof resource>)(
        id, { title, description, ...appearance }
      )
    )) as unknown as Builder.Any;
  }
  for (const edge of page.relations) {
    const source = rendererId(edge.source);
    const target = rendererId(edge.target);
    if (!ids.has(source) || !ids.has(target) || source === target) continue;
    const primary = edge.source === options?.root || edge.target === options?.root;
    builder = builder.model(({ rel }, _) => _(rel(source, target, {
      title: graphText(labels[edge.kind] ?? labels.relationship ?? edge.kind, 300),
      ...(overview && { line: 'solid', head: 'open', color: primary ? 'blue' : 'slate' }),
      metadata: { explorerLink: edge.kind.startsWith('summary:') ? edge.kind : '' }
    }))) as unknown as Builder.Any;
  }
  builder = builder.views(({ view, $include, $autoLayout }, _) => _(
    view('topology').with($include('*'), ...(resourceView ? [$autoLayout('LR', overview ? { rank: 84, node: 72 } : undefined)] : []))
  )) as unknown as Builder.Any;
  const model = overview ? builder.toLikeC4Model() : builder.toLikeC4Model({
    id: 'from-builder',
    styles: { theme: { colors: resourceColors } }
  });
  const links=new Map<string,string>();
  for(const relation of model.relationships()){const id=relation.metadata.explorerLink;if(typeof id==='string'&&id.startsWith('summary:'))links.set(relation.id,id);}
  return { model, ids, links };
}
