/// <reference types="vite/client" />
import { DefaultHandles, ElementNodeContainer, elementNode } from '@likec4/diagram/custom';
import type { NodeRenderers } from '@likec4/diagram';
import css from './overview-diagram.css?inline';

export const overviewStyles = css;

export const overviewNodes: NodeRenderers = {
  element: elementNode(({ nodeProps }) => {
    const { color, description, icon, title, viewLayoutDir } = nodeProps.data;
    const typeLabel = description && ('txt' in description ? description.txt : description.md);
    return (
      <ElementNodeContainer nodeProps={nodeProps} className="overview-node">
        {icon && <span className="overview-node-icon" aria-hidden="true">
          <span style={{ maskImage: `url("${icon}")` }} />
        </span>}
        <div className="overview-node-copy">
          {typeLabel && <div className="overview-node-type">{typeLabel}</div>}
          <div className="overview-node-title" title={title}>{title}</div>
        </div>
        <DefaultHandles direction={viewLayoutDir} />
      </ElementNodeContainer>
    );
  })
};
