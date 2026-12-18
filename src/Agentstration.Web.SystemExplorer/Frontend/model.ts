import { Builder } from '@likec4/core/builder';
import type { ThemeColor } from '@likec4/core/types';
import { GraphvizWasmAdapter, type DotSource } from '@likec4/layouts';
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
  Storage: 'slate'
};
export class OverviewGraphvizAdapter extends GraphvizWasmAdapter {
  override layoutJson(source: DotSource) {
    // Change the graph attribute written by LikeC4. Resource titles are in separate node labels.
    const orthogonal = source.replace(/^(\s*splines\s*=\s*)spline\b/m, '$1ortho') as DotSource;
    return super.layoutJson(orthogonal);
  }
}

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
      node.externalService && graphText(node.externalService.origin, 300),
      Object.hasOwn(overlayNotes, node.id) && typeof overlayNotes[node.id] === 'string'
        && graphText(overlayNotes[node.id], 300)
    ].filter(Boolean).join('\n');

    let appearance = {};
    if (node.externalService) {
      appearance = {
        icon: resourceIcon(kind),
        shape: 'browser',
        color: 'gray',
        style: { border: 'dashed', iconPosition: 'top', iconSize: 'sm' }
      };
    } else if (resourceView) {
      const overviewColor = Object.hasOwn(overviewColors, kind) ? overviewColors[kind] : 'slate';
      const color = overview ? overviewColor : 'blue';
      appearance = {
        icon: resourceIcon(kind),
        shape: 'rectangle',
        color: node.id === options?.root ? 'sky' : color,
        style: overview ? { size: 'xs', padding: 'sm', iconPosition: 'left', iconSize: 'sm' }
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
    view('topology').with($include('*'), ...(resourceView ? [$autoLayout('LR', overview ? { rank: 94, node: 62 } : undefined)] : []))
  )) as unknown as Builder.Any;
  const model=builder.toLikeC4Model();
  const links=new Map<string,string>();
  for(const relation of model.relationships()){const id=relation.metadata.explorerLink;if(typeof id==='string'&&id.startsWith('summary:'))links.set(relation.id,id);}
  return { model, ids, links };
}
