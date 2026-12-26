export interface DagCanvasNode {
  id: string;
  stepKey: string;
  label: string;
  stepType: string;
  status?: string;
  x?: number;
  y?: number;
}

export interface DagCanvasEdge {
  fromId: string;
  toId: string;
  condition?: string;
}

function nodeColor(status?: string): string {
  switch (status?.toLowerCase()) {
    case 'succeeded':
      return '#10b981';
    case 'running':
    case 'queued':
      return '#f59e0b';
    case 'failed':
      return '#ef4444';
    case 'skipped':
      return '#9ca3af';
    default:
      return '#3b82f6';
  }
}

export function DagCanvas({
  nodes,
  edges,
  selectedId,
  onSelectNode,
}: {
  nodes: DagCanvasNode[];
  edges: DagCanvasEdge[];
  selectedId?: string | null;
  onSelectNode?: (node: DagCanvasNode) => void;
}) {
  const positioned = nodes.map((n, idx) => ({
    ...n,
    px: n.x && n.x > 0 ? n.x : 110 + (idx % 4) * 200,
    py: n.y && n.y > 0 ? n.y : 80 + Math.floor(idx / 4) * 120,
  }));

  const halfW = 70;
  const halfH = 30;
  const padX = 50;
  const padY = 45;

  const minX = positioned.length > 0 ? Math.min(...positioned.map((n) => n.px - halfW)) - padX : 0;
  const minY = positioned.length > 0 ? Math.min(...positioned.map((n) => n.py - halfH)) - padY : 0;
  const maxX = positioned.length > 0 ? Math.max(...positioned.map((n) => n.px + halfW)) + padX : 680;
  const maxY = positioned.length > 0 ? Math.max(...positioned.map((n) => n.py + halfH)) + padY : 220;

  const width = Math.max(400, maxX - minX);
  const height = Math.max(180, maxY - minY);
  const byId = new Map(positioned.map((n) => [n.id, n]));

  return (
    <svg
      width="100%"
      viewBox={`${minX} ${minY} ${width} ${height}`}
      style={{ background: '#f8fafc', borderRadius: 8, border: '1px solid #e5e7eb', maxHeight: 420 }}
    >
      <defs>
        <marker id="arrow" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
          <path d="M 0 0 L 10 5 L 0 10 z" fill="#64748b" />
        </marker>
      </defs>
      {edges.map((e, i) => {
        const from = byId.get(e.fromId);
        const to = byId.get(e.toId);
        if (!from || !to) return null;
        return (
          <line
            key={i}
            x1={from.px + halfW}
            y1={from.py}
            x2={to.px - halfW - 3}
            y2={to.py}
            stroke={e.condition === 'on_failed' ? '#ef4444' : '#64748b'}
            strokeWidth={2}
            strokeDasharray={e.condition === 'on_failed' ? '5 3' : undefined}
            markerEnd="url(#arrow)"
          />
        );
      })}
      {positioned.map((n) => {
        const isSelected = selectedId === n.id || selectedId === n.stepKey;
        return (
          <g key={n.id} style={{ cursor: onSelectNode ? 'pointer' : 'default' }} onClick={() => onSelectNode?.(n)}>
            <rect
              x={n.px - halfW}
              y={n.py - halfH}
              width={halfW * 2}
              height={halfH * 2}
              rx={8}
              fill={isSelected ? '#eff6ff' : '#ffffff'}
              stroke={nodeColor(n.status)}
              strokeWidth={isSelected ? 3.5 : 2.2}
            />
            <text x={n.px} y={n.py - 5} textAnchor="middle" fontSize={12} fontWeight={600} fill="#111827">
              {n.stepKey}
            </text>
            <text x={n.px} y={n.py + 14} textAnchor="middle" fontSize={10} fill="#6b7280">
              {n.status ?? n.stepType}
            </text>
          </g>
        );
      })}
    </svg>
  );
}
