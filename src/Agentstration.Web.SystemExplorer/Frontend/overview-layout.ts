import { GraphvizWasmAdapter, type DotSource } from '@likec4/layouts';

type Point = [number, number];
type Segment = { horizontal: boolean; fixed: number; start: number; end: number };
type RouteScore = { crossings: number; overlaps: number };
type Drawing = {
  edges?: { _draw_?: { op: string; points?: Point[] }[] }[];
};

const tolerance = 0.01;

function orthogonalSegments(points: Point[]) {
  const segments: Segment[] = [];
  for (let index = 1; index < points.length; index++) {
    const [x0, y0] = points[index - 1]!;
    const [x1, y1] = points[index]!;
    const horizontal = Math.abs(y0 - y1) < tolerance;
    const vertical = Math.abs(x0 - x1) < tolerance;
    if (horizontal === vertical) continue;
    const fixed = horizontal ? y0 : x0;
    const [from, to] = horizontal ? [x0, x1] : [y0, y1];
    const start = Math.min(from, to);
    const end = Math.max(from, to);
    const previous = segments.at(-1);
    // Graphviz describes straight runs with several Bézier points. Count each run once.
    if (previous?.horizontal === horizontal && Math.abs(previous.fixed - fixed) < tolerance &&
        previous.start <= end + tolerance && start <= previous.end + tolerance) {
      previous.start = Math.min(previous.start, start);
      previous.end = Math.max(previous.end, end);
    } else {
      segments.push({ horizontal, fixed, start, end });
    }
  }
  return segments;
}

function passesThrough(segment: Segment, point: number) {
  return segment.start + tolerance < point && point < segment.end - tolerance;
}

export function scoreOverviewRoutes(json: string): RouteScore {
  const drawing: Drawing = JSON.parse(json);
  const routes = (drawing.edges ?? []).map(edge =>
    edge._draw_?.flatMap(operation => operation.op.toLowerCase() === 'b'
      ? orthogonalSegments(operation.points ?? []) : []) ?? []
  );
  let crossings = 0;
  let overlaps = 0;
  for (const [index, route] of routes.entries()) {
    for (let next = index + 1; next < routes.length; next++) {
      for (const first of route) {
        for (const second of routes[next]!) {
          if (first.horizontal !== second.horizontal) {
            if (passesThrough(first, second.fixed) && passesThrough(second, first.fixed)) crossings++;
          } else if (Math.abs(first.fixed - second.fixed) < tolerance &&
                     Math.min(first.end, second.end) - Math.max(first.start, second.start) > tolerance) {
            overlaps++;
          }
        }
      }
    }
  }
  return { crossings, overlaps };
}

export class OverviewGraphvizAdapter extends GraphvizWasmAdapter {
  override async layoutJson(source: DotSource) {
    // Keep LikeC4's card dimensions even when Graphviz measures a longer label.
    const orthogonal = source.replace(/^(\s*splines\s*=\s*)spline\b/m, '$1ortho')
      .replace(/^(\s*node\s*\[)/m, '$1fixedsize=true, ') as DotSource;
    let best = await super.layoutJson(orthogonal);
    let score = scoreOverviewRoutes(best);
    for (const order of ['in', 'out']) {
      if (score.crossings === 0 && score.overlaps === 0) break;
      const ordered = orthogonal.replace(/^(\s*graph\s*\[)/m, `$1ordering=${order}, `) as DotSource;
      try {
        const candidate = await super.layoutJson(ordered);
        const next = scoreOverviewRoutes(candidate);
        if (next.crossings < score.crossings ||
            next.crossings === score.crossings && next.overlaps < score.overlaps) {
          best = candidate;
          score = next;
        }
      } catch {
        // A failed alternative leaves the best successful layout available.
      }
    }
    return best;
  }
}
