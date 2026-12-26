export function StatusBadge({ label }: { label: string }) {
  const normalized = label.toLowerCase();
  let bg = '#e2e8f0';
  let color = '#0f172a';

  if (['online', 'succeeded', 'ready', 'healthy', 'valid'].includes(normalized)) {
    bg = '#d1fae5';
    color = '#065f46';
  } else if (['running', 'queued', 'draining'].includes(normalized)) {
    bg = '#fef3c7';
    color = '#92400e';
  } else if (['failed', 'offline', 'cancelled', 'error'].includes(normalized)) {
    bg = '#fee2e2';
    color = '#991b1b';
  }

  return (
    <span
      style={{
        display: 'inline-block',
        padding: '0.2rem 0.55rem',
        borderRadius: '999px',
        fontSize: '0.75rem',
        fontWeight: 600,
        background: bg,
        color,
      }}
    >
      {label}
    </span>
  );
}
