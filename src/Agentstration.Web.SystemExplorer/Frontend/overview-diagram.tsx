/// <reference types="vite/client" />
import { DefaultHandles, ElementNodeContainer, elementNode } from '@likec4/diagram/custom';
import type { NodeRenderers } from '@likec4/diagram';
import { createContext, useContext, useState } from 'react';
import { resourceIcon } from './resource-icons';
import css from './overview-diagram.css?inline';

export const overviewStyles = css;
export const OverviewProviderTooltips = createContext<ReadonlyMap<string, string>>(new Map());

function ProviderBadge({ label }: { label: string }) {
  const [dismissed, setDismissed] = useState(false);
  return (
    <span className="overview-provider" data-dismissed={dismissed} onMouseEnter={() => setDismissed(false)}>
      <button type="button" className="overview-provider-toggle nodrag nopan" aria-label={label}
        onFocus={() => setDismissed(false)}
        onClick={event => {
          event.stopPropagation();
          event.currentTarget.focus();
          setDismissed(false);
        }}
        onKeyDown={event => {
          if (event.key === 'Enter' || event.key === ' ') event.stopPropagation();
          if (event.key === 'Escape') {
            event.stopPropagation();
            setDismissed(true);
          }
        }}>
        <span aria-hidden="true" style={{ maskImage: `url("${resourceIcon('ExtensionRegistration')}")` }} />
      </button>
      <span className="overview-provider-tooltip" aria-hidden="true">{label}</span>
    </span>
  );
}

export const overviewNodes: NodeRenderers = {
  element: elementNode(({ nodeProps }) => {
    const { description, icon, title, viewLayoutDir } = nodeProps.data;
    const provider = useContext(OverviewProviderTooltips).get(nodeProps.id);
    const typeLabel = description && ('txt' in description ? description.txt : description.md);
    return (
      <ElementNodeContainer nodeProps={nodeProps} className="overview-node">
        {icon && <span className="overview-node-icon" aria-hidden="true">
          <span style={{ maskImage: `url("${icon}")` }} />
        </span>}
        <div className={provider ? 'overview-node-copy has-provider' : 'overview-node-copy'}>
          {typeLabel && <div className="overview-node-type">{typeLabel}</div>}
          <div className="overview-node-title" title={title}>{title}</div>
        </div>
        {provider && <ProviderBadge label={provider} />}
        <DefaultHandles direction={viewLayoutDir} />
      </ElementNodeContainer>
    );
  })
};
