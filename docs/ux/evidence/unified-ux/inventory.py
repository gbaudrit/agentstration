"""Reconcile the #1127, #1121 and #1257 inventories using versioned source only.

Run at the repository root with Python 3.10+ and Git. The pinned revision is
the pre-qualification main commit. A dirty working tree does not affect output.
"""
import csv
from collections import Counter, defaultdict
from hashlib import sha256
import json
from pathlib import Path
import re
import subprocess
import tarfile
import xml.etree.ElementTree as ET


commit = '52324dbb684f5383dcef8aa44d10ec7af373b624'
out = Path('docs/ux/evidence/unified-ux')
out.mkdir(parents=True, exist_ok=True)


def read(path):
    return subprocess.check_output(['git', 'show', f'{commit}:{path}']).decode().replace('\r\n', '\n')


def inventory(name):
    return json.loads(read(f'docs/ux/{name}.json'))


def write(name, columns, rows):
    with (out / name).open('w', encoding='utf-8', newline='') as stream:
        writer = csv.writer(stream, lineterminator='\n')
        writer.writerow(columns)
        writer.writerows(rows)


def join(items):
    return ' | '.join(sorted(set(items)))


forms = inventory('formulaires-tous-ecrans/inventory')
collections = inventory('collection-surfaces-1121')
previews = inventory('collection-previews-1257')
proof = inventory('evidence/1257/validation')
field_coverage = dict(re.findall(r"source: '([^']+)', kind: '([^']+)'",
                                 read('automation/playwright/src/coverage/form-adoption-coverage.ts')))
field_routes = {item['path']: item['routes'] for item in forms['screens']}
inspected = {row['id']: row for row in previews['surfaces']}
renderers = collections['frames'] + collections['specialized']
index = defaultdict(list)
for item in renderers:
    index[item['source']].append(item)
historical = defaultdict(list)
for item in previews['lists']:
    historical[item['source']].append(item['family'])
native = {
    'EntryEditor': 'Radio for primary input',
    'FlowRuns': 'Local filters. Status and trigger lack explicit labels. Version and deployment rely on placeholders.',
    'NewFlow': 'Flow kind and template radio groups',
    'NewToolDefinition': 'Tool kind radio group',
    'Packs': 'ZIP upload',
    'ResourceScopes': 'Kind filter',
    'RunEvents': 'Level filter',
    'StructuredSelectionPicker': 'Field selection checkbox',
    'Tasks': 'Console search and status, workspace and attention filters',
    'ValueBindingRequirementEditor': 'Typed literal editor',
    'ClearableText': 'Shared text control implementation',
    'MainLayout': 'Context search and command palette',
    'ResourceActivationToggle': 'Activation switch',
    'FlowDataMappingEditor': 'Mapping combobox',
    'Home': 'Workplace dashboard navigation'
}
contracts = set('''FormField FormSection FormGrid FormActions FormCheckbox ClearableText ClearableSelect ClearableNumber
ResourceIdentityFields ResourceIdentityEditor ResourceIdentitySummary ResourceScopeFormField ResourceDefinitionForm
CreationWizard ModalFrame ConfirmationDialog ResourceDetailsTemplate ConsoleResourceDetailsTemplate UnsavedNavigationGuard
ResourceHeader ResourceNavigation ResourceCollectionTemplate CollectionView CollectionPager CollectionIdentity
ResourceScopeBadge CollectionActions CollectionVersion ResourceToolbar FilterBar SearchBox ResourceCollectionPreview
ResourcePreviewPanel ResourceSummary ResourceQuickActions'''.split())
sources = {}
catalogs = {}
with subprocess.Popen(['git', 'archive', commit, 'src'], stdout=subprocess.PIPE) as archive:
    with tarfile.open(fileobj=archive.stdout, mode='r|') as files:
        for entry in files:
            if not entry.isfile():
                continue
            if entry.name.endswith('.resx') and entry.name.startswith(
                    ('src/Agentstration.Console', 'src/Agentstration.Web', 'src/Agentstration.Workplace')):
                root = ET.fromstring(files.extractfile(entry).read())
                keys = [field.attrib['name'] for field in root.findall('data')]
                if len(keys) != len(set(keys)):
                    raise SystemExit(f'Duplicate key in {entry.name}')
                catalogs[entry.name] = set(keys)
            if entry.name.endswith(('.razor', '.cshtml')):
                sources[entry.name] = files.extractfile(entry).read().decode()
    if archive.wait():
        raise SystemExit('git archive failed')
neutral = {name for name in catalogs if not name.endswith('.fr-FR.resx')}
for path in neutral:
    if catalogs[path] != catalogs.get(path.replace('.resx', '.fr-FR.resx')):
        raise SystemExit(f'Catalog mismatch in {path}')
if len(catalogs) != 2 * len(neutral):
    raise SystemExit('French catalog without neutral pair.')

tags = {path: re.findall(r'<([A-Za-z][A-Za-z0-9]*)\b', content) for path, content in sources.items()}
routes = {path: re.findall(r'^\s*@page\s+"([^"]+)"', content, re.M) for path, content in sources.items()}
references = defaultdict(set)
for path, components in tags.items():
    for component in components:
        references[component].add(path)

rows = []
found_frames = Counter()
for path, content in sorted(sources.items()):
    name = Path(path).stem
    controls = Counter(tags[path])
    fields = [t for t in controls if t in contracts]
    raw = set(controls).intersection('input select textarea InputText InputCheckbox InputNumber InputSelect InputFile InputRadio'.split())
    reason = ''
    if raw:
        reason = ('Static Razor Pages controls and clear-label tag helper.' if path.endswith('.cshtml')
                  else native.get(name, 'Review native control'))
    if name != 'ResourceCollectionTemplate':
        for kind, item_type in re.findall(r'<(CollectionView|ResourceCollectionTemplate)\b[^>]*\bTItem="([^"]+)"', content):
            found_frames[path, kind, item_type] += 1
    if not (routes[path] or fields or raw or path in index or path in field_routes or path in forms['helpers']):
        continue
    rows.append([path, join(routes[path]), join(field_routes.get(path, [])), field_coverage.get(path, ''),
                 'yes' if path in forms['helpers'] else '', join(fields), join(raw), reason,
                 join(x['id'] for x in index[path] if x.get('mounting') != 'unmounted-legacy'),
                 join(historical[path]), join(t for t in controls if t.endswith(('ResourcePreview', 'ResourceSummary')))])
write('adoption.csv', ['source', 'current @page', 'historical form routes', 'field catalog kind', 'historical helper',
                       'direct shared components', 'native controls', 'native purpose or gap',
                       'mounted collection IDs in #1121', 'list families in #1257', 'family Preview or Summary tags'], rows)

expected_frames = Counter((item['source'], item['renderer'], item['itemType']) for item in collections['frames'])
if expected_frames != found_frames:
    raise SystemExit(f'Frame mismatches: {expected_frames - found_frames}, {found_frames - expected_frames}')
if field_routes.keys() != field_coverage.keys() or not field_routes.keys() <= sources.keys():
    raise SystemExit('Reconcile form inventory and field coverage sources.')
if len(set(item['id'] for item in renderers)) != len(renderers):
    raise SystemExit('Duplicate inventory ID.')
if not (index.keys() | historical.keys()) <= sources.keys():
    raise SystemExit('The inventory refers to an absent source.')

added = {
    'applied-bootstrap-profile-list': 'Operational history by version and target',
    'applied-bootstrap-version-resources': 'Applied resource records in version history',
    'bootstrap-startup-resource-progress': 'Live bootstrap progress',
    'data-source-query-configuration-summary': 'Saved values. New standalone overview differs from embedded Summary.',
    'data-materializations-collection': 'Later resource list. Open and version editing, no Preview.',
    'data-space-configuration-summary': 'Saved values',
    'data-space-model-properties': 'Schema properties',
    'data-spaces-collection': 'Later resource list. Open and configuration link, no Preview.',
    'bootstrap-plan-profile-targets': 'Plan target choices',
    'bootstrap-plan-preview-targets': 'Planned target values',
    'operation-content-contract-schema-choices': 'Schema selection',
    'source-value-inspector-json-values': 'Structured values',
    'agent-run-causality': 'Execution history',
    'execution-token-chronology': 'Execution history',
    'execution-tool-attempt-technical-details': 'Attempt details',
    'data-source-query-preview-results': 'Data result rows',
    'source-overview-pipeline': 'Pipeline steps',
    'data-space-model-revisions': 'Model version history',
    'materialization-diagnostic-results': 'Conversion diagnostics'
}
current = {row['id']: row for row in renderers}
retired = {item['surface']['id']: item['reason'] for item in collections['retiredSurfaces']}
delta = []
for key in sorted(current.keys() ^ inspected.keys()):
    row = current.get(key) or inspected[key]
    delta.append([key, row['source'], join(row['routes']), 'added' if key in current else 'historical',
                  added.get(key) or retired.get(key) or 'Review required'])
write('preview-delta.csv', ['ID', 'source', 'catalog routes', 'relative to #1257', 'assessment'], delta)

reuse = []
for path, components in sorted(tags.items()):
    if not path.endswith('ResourcePreview.razor'):
        continue
    name = Path(path).stem
    for summary in sorted(t for t in components if t.endswith('ResourceSummary')):
        reuse.append([name, summary, join(Path(p).stem for p in references[name]),
                      join(Path(p).stem for p in references[summary] if not p.endswith('Preview.razor'))])
write('summary-reuse.csv', ['Preview adapter', 'family Summary', 'Preview hosts', 'other Summary consumers'], reuse)

drift = []
for path, saved_hash in sorted(proof['productSources'].items()):
    try:
        actual = sha256(read(path).encode()).hexdigest()
    except subprocess.CalledProcessError:
        actual = 'missing'
    if saved_hash != actual:
        drift.append([path, actual])
write('preview-source-drift.csv', ['source', 'current SHA-256 LF'], drift)
print(commit, len(sources), 'markup files,', len(rows), 'rows,', sum(map(len, routes.values())), 'route declarations')
print('Neutral / fr-FR catalog pairs', len(neutral))
print('Form catalog', Counter(field_coverage.values()))
print('Retired form helpers', sorted(set(forms['helpers']) - sources.keys()))
print('Form locations changed', [Path(k).stem for k, v in field_routes.items() if sorted(v) != sorted(routes[k])])
print('Frame types', Counter(row['renderer'] for row in collections['frames']))
print('Historical matches', len(current.keys() & inspected.keys()), 'delta', len(delta))
print('Summary references', len(reuse), len(set(r[1] for r in reuse)))
print('Changed or missing product sources', len(drift), '/', len(proof['productSources']))
