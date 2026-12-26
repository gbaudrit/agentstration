/// <reference types="vite/client" />
import { DefaultHandles, ElementNodeContainer, elementNode } from '@likec4/diagram/custom';
import type { NodeRenderers } from '@likec4/diagram';
import { createContext, useContext, useEffect, useState } from 'react';
import { resourceIcons } from './resource-icons.generated';
import css from './overview-diagram.css?inline';

export const overviewStyles = css;
export interface OverviewCard {
  scopeMarker: string;
  scopeLabel: string;
  detailsHref: string | null;
  hasQuickActions?: boolean;
  subtitle?: string | null;
  subtitleTooltip?: string | null;
}
export interface OverviewAction {
  id: string;
  icon: string;
  label: string;
  href: string;
}
type LoadActions = (rendererId: string) => Promise<readonly OverviewAction[]>;

export const OverviewCardContext = createContext<{
  cards: ReadonlyMap<string, OverviewCard>;
  openLabel?: string;
  loadActions?: LoadActions;
}>({ cards: new Map() });

export const overviewNodes: NodeRenderers = {
  element: elementNode(({ nodeProps }) => {
    const { description, icon, title, viewLayoutDir } = nodeProps.data;
    const { cards, openLabel, loadActions } = useContext(OverviewCardContext);
    const card = cards.get(nodeProps.id);
    const typeLabel = description && ('txt' in description ? description.txt : description.md);
    const [hovered, setHovered] = useState(false);
    const [focused, setFocused] = useState(false);
    const [result, setResult] = useState<{ card: OverviewCard; load: LoadActions; actions: readonly OverviewAction[] }>();
    const current = result?.card === card && result?.load === loadActions ? result : undefined;
    const active = hovered || focused || nodeProps.selected;

    useEffect(() => {
      if (!active || current || !card?.hasQuickActions || !loadActions) return;
      let listening = true;
      const timer = window.setTimeout(() => {
        void loadActions(nodeProps.id).then(actions => {
          if (listening) setResult({ card, load: loadActions, actions });
        }).catch(() => { /* Keep the existing details link if the lookup fails. */ });
      }, 120);
      return () => { listening = false; window.clearTimeout(timer); };
    }, [active, card, current, loadActions, nodeProps.id]);

    const actions = current?.actions.length ? current.actions : card?.detailsHref && openLabel ? [
      { id: 'open', icon: 'arrow-up-right', label: openLabel, href: card.detailsHref }
    ] : [];
    return (
      <ElementNodeContainer nodeProps={nodeProps} className="overview-node">
        <div className="overview-node-body" onPointerEnter={() => setHovered(true)} onPointerLeave={() => setHovered(false)}
          onFocusCapture={() => setFocused(true)} onBlurCapture={event => {
            if (!event.currentTarget.contains(event.relatedTarget)) setFocused(false);
          }}>
          <div className="overview-node-header">
            {icon && <span className="overview-node-icon" aria-hidden="true" style={{ maskImage: `url("${icon}")` }} />}
            {typeLabel && <div className="overview-node-type" title={typeLabel}>{typeLabel}</div>}
          </div>
          <div className="overview-node-caption">
            <div className="overview-node-title" title={title}>{title}</div>
            {card?.subtitle && <div className="overview-node-subtitle" title={card.subtitleTooltip ?? card.subtitle}>{card.subtitle}</div>}
          </div>
          <div className="overview-node-footer">
            <div className="overview-node-actions">
              {actions.map(action => <a key={action.id}
                className={`overview-node-action nodrag nopan${action.id === 'open' ? ' overview-node-open' : ''}`}
                href={action.href} title={action.label} aria-label={`${action.label} — ${title}`}
                onClick={event => event.stopPropagation()}
                onKeyDown={event => {
                  if (event.key === 'Enter' || event.key === ' ') event.stopPropagation();
                }}>
                <span aria-hidden="true" style={{ maskImage: `url("${resourceIcons[action.icon] ?? resourceIcons['arrow-up-right']}")` }} />
              </a>)}
            </div>
            {card && <span className="overview-node-scope" title={card.scopeLabel}>
              <span aria-hidden="true">{card.scopeMarker}</span><span className="overview-sr-only">{card.scopeLabel}</span>
            </span>}
          </div>
        </div>
        <DefaultHandles direction={viewLayoutDir} />
      </ElementNodeContainer>
    );
  })
};
