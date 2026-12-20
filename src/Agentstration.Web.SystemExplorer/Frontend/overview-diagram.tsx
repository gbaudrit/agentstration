/// <reference types="vite/client" />
import { DefaultHandles, ElementNodeContainer, elementNode } from '@likec4/diagram/custom';
import type { NodeRenderers } from '@likec4/diagram';
import { createContext, useContext } from 'react';
import { resourceIcons } from './resource-icons.generated';
import css from './overview-diagram.css?inline';

export const overviewStyles = css;
export interface OverviewCard {
  scopeMarker: string;
  scopeLabel: string;
  detailsHref: string | null;
}
export const OverviewCardContext = createContext<{
  cards: ReadonlyMap<string, OverviewCard>;
  openLabel?: string;
}>({ cards: new Map() });

export const overviewNodes: NodeRenderers = {
  element: elementNode(({ nodeProps }) => {
    const { description, icon, title, viewLayoutDir } = nodeProps.data;
    const { cards, openLabel } = useContext(OverviewCardContext);
    const card = cards.get(nodeProps.id);
    const typeLabel = description && ('txt' in description ? description.txt : description.md);
    return (
      <ElementNodeContainer nodeProps={nodeProps} className="overview-node">
        <div className="overview-node-header">
          {icon && <span className="overview-node-icon" aria-hidden="true" style={{ maskImage: `url("${icon}")` }} />}
          {typeLabel && <div className="overview-node-type">{typeLabel}</div>}
          {card && <span className="overview-node-scope" title={card.scopeLabel}>
            <span aria-hidden="true">{card.scopeMarker}</span><span className="overview-sr-only">{card.scopeLabel}</span>
          </span>}
          {card?.detailsHref && openLabel && <a className="overview-node-open nodrag nopan"
            href={card.detailsHref} title={openLabel} aria-label={`${openLabel} — ${title}`}
            onClick={event => event.stopPropagation()}
            onKeyDown={event => {
              if (event.key === 'Enter' || event.key === ' ') event.stopPropagation();
            }}>
            <span aria-hidden="true" style={{ maskImage: `url("${resourceIcons['arrow-up-right']}")` }} />
          </a>}
        </div>
        <div className="overview-node-title" title={title}>{title}</div>
        <DefaultHandles direction={viewLayoutDir} />
      </ElementNodeContainer>
    );
  })
};
