import {test} from 'node:test';
import assert from 'node:assert/strict';
import {buildModel,rendererId,GraphPage} from './model';
import {OverviewGraphvizAdapter, scoreOverviewRoutes} from './overview-layout';
import {layoutLikeC4Model,GraphvizWasmAdapter,type DotSource} from '@likec4/layouts';
import {resourceIcon} from './resource-icons';
import {resourceIcons} from './resource-icons.generated';
const node=(id:string,name='same-name')=>({id,identity:{kind:'Agent',name},state:'draft'});
test('native titles, types and supervision notes retain normal-text contrast after layout', async () => {
  function luminance(hex: string) {
    assert.match(hex, /^#[0-9a-f]{6}$/i);
    const linear = (offset: number) => {
      const channel = parseInt(hex.slice(offset, offset + 2), 16) / 255;
      return channel <= .04045 ? channel / 12.92 : ((channel + .055) / 1.055) ** 2.4;
    };
    return .2126 * linear(1) + .7152 * linear(3) + .0722 * linear(5);
  }
  const input: GraphPage = {
    nodes: [node('root'), node('agent'), {
      ...node('external'), externalService: { origin: 'https://public.invalid', inputId: 'url' }
    }],
    relations: []
  };
  const graphviz = new GraphvizWasmAdapter();
  try {
    for (const options of [undefined, { mode: 'resource', root: 'root' }]) {
      const { model } = buildModel(input, {}, { agent: 'Observed' }, options);
      const layout = await layoutLikeC4Model(model, { graphviz });
      const nodes = layout.view('topology').$view.nodes;
      assert.equal(nodes.length, 3);
      assert.equal(nodes.find(n => n.id === rendererId('agent'))?.description?.txt, 'Agent\nObserved');
      for (const item of nodes) {
        const { fill, hiContrast, loContrast } = layout.$styles.colors(item.color).elements;
        const background = luminance(fill);
        for (const text of [hiContrast, loContrast]) {
          const foreground = luminance(text);
          const contrast = (Math.max(foreground, background) + .05) / (Math.min(foreground, background) + .05);
          assert.ok(contrast >= 4.5, `${item.color} node: ${text} on ${fill} has contrast ${contrast}`);
        }
      }
    }
  } finally {
    graphviz.dispose();
  }
});

test('resource focus uses local product icons and native rectangles without changing identities or arrow direction',async()=>{
 const input:GraphPage={nodes:[node('agent'),{...node('data'),identity:{kind:'DataSource',name:'Data'}}],relations:[{source:'agent',target:'data',kind:'exact-dependency'}]};
 const before=JSON.stringify(input);const result=buildModel(input,{'kind:DataSource':'Source de données'}, {},{mode:'resource',root:'data'});
 const view=result.model.view('topology').$view;
 assert.equal(view.autoLayout.direction,'LR');
 assert.deepEqual(view.nodes.find(n=>n.id===rendererId('data'))?.description,{txt:'Source de données'});
 for(const item of view.nodes){assert.equal(item.shape,'rectangle');assert.match(item.icon??'',/^data:image\/svg\+xml,/);}
 assert.notEqual(view.nodes.find(n=>n.id===rendererId('data'))?.color,view.nodes.find(n=>n.id===rendererId('agent'))?.color);
 assert.notEqual(resourceIcon('Agent'),resourceIcon('Tool'));
 assert.equal(resourceIcon('Projection'),resourceIcons.route);
 assert.equal(resourceIcon('Knowledge'),resourceIcons.brain);
 assert.equal(resourceIcon('KnowledgeVersion'),resourceIcons.brain);
 assert.equal(resourceIcon('__proto__'),resourceIcon('unknown-kind'));
 assert.equal(JSON.stringify(input),before);
 const graphviz=new GraphvizWasmAdapter();
 try{const layout=await layoutLikeC4Model(result.model,{graphviz});assert.equal(layout.view('topology').$view.edges.length,1);}finally{graphviz.dispose();}
});
test('canonical identities remain collision-free for homonyms, unicode, punctuation and hostile renderer expressions',()=>{
 const ids=['resource:one','resource:two','a.b','a_b','é','e\u0301','__proto__','a\"; resource attacker'];
 assert.equal(new Set(ids.map(rendererId)).size,ids.length);
 for(const id of ids)assert.match(rendererId(id),/^n[0-9a-f]+$/);
 const input={nodes:ids.map(id=>node(id)),relations:[]};const {model,ids:mapping}=buildModel(input);
 assert.equal([...model.elements()].length,ids.length);
 for(const id of ids)assert.equal(mapping.get(rendererId(id)),id);
 assert.deepEqual([...buildModel({nodes:[...input.nodes].reverse(),relations:[]}).ids],[...mapping]);
});
test('layout consumes the builder model without mutating semantic input or including unknown endpoints',async()=>{
 const input:GraphPage={nodes:[node('resource:a','<img src=x onerror=alert(1)>'),node('resource:b')],relations:[{source:'resource:a',target:'resource:b',kind:'system-membership'},{source:'resource:a',target:'private',kind:'exact-dependency'}]};
 const before=JSON.stringify(input);const {model}=buildModel(input,{'system-membership':'Appartenance logique'});
 assert.equal([...model.relationships()].length,1);
 const graphviz=new GraphvizWasmAdapter();
 try{const layout=await layoutLikeC4Model(model,{graphviz});assert.equal(layout.view('topology').$view.nodes.length,2);assert.ok(layout.view('topology').$view.bounds.width>0);}finally{graphviz.dispose();}
 assert.equal(JSON.stringify(input),before);
});
test('bounded pages and duplicate IDs fail before layout',()=>{
 assert.throws(()=>buildModel({nodes:Array.from({length:101},(_,i)=>node(String(i))),relations:[]}),/explorer_page_limit/);
 assert.throws(()=>buildModel({nodes:[node('a'),node('a')],relations:[]}),/explorer_duplicate_identity/);
});
test('volatile localized overlay notes do not alter graph input or canonical mapping',()=>{
 const input:GraphPage={nodes:[node('resource:a')],relations:[]}; const before=JSON.stringify(input);
 const plain=buildModel(input); const decorated=buildModel(input,{}, {'resource:a':'Observed: 1; <img src=x>', 'hidden':'private'});
 assert.equal([...decorated.model.elements()].length,1);
 assert.deepEqual([...plain.ids],[...decorated.ids]); assert.equal(JSON.stringify(input),before);
});
test('summary links retain a safe callback identity independent of hostile labels and native relationship IDs',async()=>{
 const input:GraphPage={nodes:[node('agent'),node('tool')],relations:[{source:'agent',target:'tool',kind:'summary:abc'}]};
 const {model,links}=buildModel(input,{'summary:abc':'via Nantes access · 2.0.0 <img src=x>'});
 const relation=[...model.relationships()][0]!;
 assert.equal(links.get(relation.id),'summary:abc');assert.equal(relation.title,'via Nantes access · 2.0.0 <img src=x>');
 const graphviz=new GraphvizWasmAdapter();
 try {const layout=await layoutLikeC4Model(model,{graphviz});const edge=layout.view('topology').$view.edges[0]!;assert.ok(edge.relations.some(id=>links.get(id)==='summary:abc'));} finally {graphviz.dispose();}
 assert.equal(buildModel({nodes:input.nodes,relations:[{source:'agent',target:'tool',kind:'exact-dependency'}]}).links.size,0);
});

test('external declarations use distinct native browser shapes and dashed borders without becoming managed resources',async()=>{
 const service=node('resource:service','API');
 const endpoint={...service,id:'external-service:service:baseUrl',state:'declared-external-service',externalService:{origin:'https://public.invalid',inputId:'baseUrl'}};
 const input:GraphPage={nodes:[service,endpoint],relations:[{source:service.id,target:endpoint.id,kind:'declared-external-service'}]};
 const before=JSON.stringify(input);const result=buildModel(input,{'kind:Agent':'Agent','kind:ExternalService':'Service externe'}, {},{mode:'resource',root:service.id});
 const external=result.model.view('topology').$view.nodes.find(item=>item.id===rendererId(endpoint.id))!;
 assert.equal(external.shape,'browser');assert.equal(external.style.border,'dashed');
 assert.match(external.description?.txt??'',/Service externe\nhttps:\/\/public.invalid/);
 assert.notEqual(external.color,result.model.view('topology').$view.nodes.find(item=>item.id===rendererId(service.id))!.color);
 assert.equal(JSON.stringify(input),before);
 const graphviz=new GraphvizWasmAdapter();
 try{const layout=await layoutLikeC4Model(result.model,{graphviz});assert.equal(layout.view('topology').$view.edges.length,1);}finally{graphviz.dispose();}
});


test('overview fits short names, long names and remote services in cards of equal width', async () => {
  const service = { ...node('service'), identity: { kind: 'ConnectedService', name: 'API' } };
  const input: GraphPage = {
    nodes: [
      node('agent', 'Nantes – Assistant de veille et de mémoire privée'.repeat(4)),
      service,
      { ...service, id: 'endpoint', externalService: { origin: 'https://public.invalid', inputId: 'url' } }
    ],
    relations: [{ source: 'agent', target: 'service', kind: 'summary:1' }, { source: 'service', target: 'endpoint', kind: 'summary:2' }]
  };
  const { model } = buildModel(input, {}, {}, { mode: 'overview', root: 'agent' });
  const graphviz = new OverviewGraphvizAdapter();
  try {
    const view = (await layoutLikeC4Model(model, { graphviz })).view('topology').$view;
    assert.equal(new Set(view.nodes.map(item => item.width)).size, 1);
    const remote = view.nodes.filter(item => item.id !== rendererId('agent'));
    assert.equal(remote.length, 2);
    assert.ok(remote.every(item => item.shape === 'browser' && item.style.border === 'dashed'));
  } finally {
    graphviz.dispose();
  }
});

test('overview routes solid right-angle connectors and retains their selection IDs', async () => {
  const edges = [
    ['agent', 'knowledge'], ['knowledge', 'source-a'], ['knowledge', 'source-b'],
    ['source-a', 'storage'], ['source-b', 'storage'], ['knowledge', 'storage']
  ];
  const input: GraphPage = {
    nodes: ['agent', 'knowledge', 'source-a', 'source-b', 'storage'].map(id => node(id, id)),
    relations: edges.map(([source, target], index) => ({ source, target, kind: `summary:${index}` }))
  };
  const labels = Object.fromEntries(input.relations.map(edge => [edge.kind, 'Données partagées']));
  const { model, links } = buildModel(input, labels, {}, { mode: 'overview', root: 'agent' });
  const graphviz = new OverviewGraphvizAdapter();
  try {
    const view = (await layoutLikeC4Model(model, { graphviz })).view('topology').$view;
    assert.equal(view.edges.length, input.relations.length);
    assert.ok(view.edges.some(edge => new Set(edge.points.map(point => point[0])).size > 1
      && new Set(edge.points.map(point => point[1])).size > 1));
    for (const edge of view.edges) {
      assert.equal(edge.line, 'solid');
      assert.ok(edge.points.slice(1).every(([x, y], i) => edge.points[i]![0] === x || edge.points[i]![1] === y));
      assert.ok(edge.relations.some(id => links.has(id)));
      assert.ok(edge.labelBBox);
    }
    const detail = buildModel(input, labels, {}, { mode: 'resource', root: 'agent' });
    assert.ok(detail.model.view('topology').$view.edges.every(edge => edge.line !== 'solid'));
  } finally {
    graphviz.dispose();
  }
});

test('overview layout removes an avoidable crossing between a direct link and a shared storage branch', async () => {
  const edges = [
    ['agent', 'know'], ['flow-11', 'agent'], ['flow-22', 'agent'],
    ['know', 'source-a'], ['know', 'store-b'], ['know', 'source-b'],
    ['source-b', 'store-b'], ['source-a', 'store-a'], ['store-a', 'storage'], ['store-b', 'storage']
  ];
  const input: GraphPage = {
    nodes: [...new Set(edges.flat())].map(id => node(id, id)),
    relations: edges.map(([source, target], index) => ({ source, target, kind: `summary:${index}` }))
  };
  const labels = Object.fromEntries(input.relations.map(edge => [edge.kind, 'Données partagées']));
  const { model, links } = buildModel(input, labels, {}, { mode: 'overview', root: 'agent' });
  let baseline = { crossings: 0, overlaps: 0 };
  class BaselineAdapter extends GraphvizWasmAdapter {
    override async layoutJson(source: DotSource) {
      const result = await super.layoutJson(source.replace('splines=spline', 'splines=ortho') as DotSource);
      baseline = scoreOverviewRoutes(result);
      return result;
    }
  }
  let best = baseline;
  class MeasuredAdapter extends OverviewGraphvizAdapter {
    override async layoutJson(source: DotSource) {
      const result = await super.layoutJson(source);
      best = scoreOverviewRoutes(result);
      return result;
    }
  }
  const reference = new BaselineAdapter();
  const measured = new MeasuredAdapter();
  try {
    await layoutLikeC4Model(model, { graphviz: reference });
    const view = (await layoutLikeC4Model(model, { graphviz: measured })).view('topology').$view;
    assert.ok(baseline.crossings > 0);
    assert.deepEqual(best, { crossings: 0, overlaps: 0 });
    assert.equal(view.nodes.find(item => item.id === rendererId('agent'))?.style.size, 'sm');
    assert.deepEqual(
      new Set(view.edges.flatMap(edge => edge.relations.map(id => links.get(id)))),
      new Set(input.relations.map(edge => edge.kind))
    );
  } finally {
    reference.dispose();
    measured.dispose();
  }
});
