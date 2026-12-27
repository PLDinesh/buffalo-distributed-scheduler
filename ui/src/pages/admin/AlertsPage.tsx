import { useCallback, useEffect, useState } from 'react';
import { fetchJson, type AlertInstanceDto, type AlertRuleDto } from '../../api/client';
import { useAuth } from '../../auth/AuthContext';
import { StatusBadge } from '../../components/StatusBadge';

const EVENT_TYPES = ['RunFailed', 'RunSucceeded', 'StepFailed', 'SlaWarning', 'SlaBreached', 'AgentOffline'];
const CHANNEL_TYPES = ['InApp', 'Webhook', 'Email'];

export function AlertsPage() {
  const { hasRole } = useAuth();
  const isAdmin = hasRole('Admin');
  const canOperate = isAdmin || hasRole('Operator');

  const [alerts, setAlerts] = useState<AlertInstanceDto[]>([]);
  const [rules, setRules] = useState<AlertRuleDto[]>([]);
  const [statusFilter, setStatusFilter] = useState('');
  const [error, setError] = useState('');

  // Rule form
  const [ruleName, setRuleName] = useState('');
  const [eventType, setEventType] = useState('RunFailed');
  const [channelType, setChannelType] = useState('Webhook');
  const [targetConfig, setTargetConfig] = useState('{"url":"https://example.invalid/webhook"}');

  const load = useCallback(async () => {
    try {
      const qs = statusFilter ? `?status=${encodeURIComponent(statusFilter)}` : '';
      const [a, r] = await Promise.all([
        fetchJson<AlertInstanceDto[]>(`/api/alerts${qs}`),
        fetchJson<AlertRuleDto[]>('/api/alert-rules'),
      ]);
      setAlerts(a);
      setRules(r);
    } catch (e) {
      setError(String(e));
    }
  }, [statusFilter]);

  useEffect(() => {
    let active = true;
    const qs = statusFilter ? `?status=${encodeURIComponent(statusFilter)}` : '';
    void Promise.all([
      fetchJson<AlertInstanceDto[]>(`/api/alerts${qs}`),
      fetchJson<AlertRuleDto[]>('/api/alert-rules'),
    ])
      .then(([a, r]) => {
        if (!active) return;
        setAlerts(a);
        setRules(r);
      })
      .catch((e) => { if (active) setError(String(e)); });
    return () => { active = false; };
  }, [statusFilter]);

  async function acknowledge(id: string) {
    await fetchJson(`/api/alerts/${id}/acknowledge`, { method: 'POST' });
    await load();
  }

  async function resolve(id: string) {
    await fetchJson(`/api/alerts/${id}/resolve`, { method: 'POST' });
    await load();
  }

  async function createRule() {
    if (!ruleName.trim()) return;
    setError('');
    try {
      await fetchJson('/api/alert-rules', {
        method: 'POST',
        body: JSON.stringify({
          name: ruleName.trim(),
          eventType,
          channelType,
          targetConfigJson: targetConfig,
          isEnabled: true,
        }),
      });
      setRuleName('');
      await load();
    } catch (e) {
      setError(String(e));
    }
  }

  async function deleteRule(id: string) {
    await fetchJson(`/api/alert-rules/${id}`, { method: 'DELETE' });
    await load();
  }

  return (
    <div>
      <div className="row" style={{ justifyContent: 'space-between', marginBottom: '0.75rem' }}>
        <h2 style={{ margin: 0 }}>Alerts Inbox &amp; Rules</h2>
        <div className="row">
          <select value={statusFilter} onChange={(e) => setStatusFilter(e.target.value)}>
            <option value="">All Statuses</option>
            <option value="New">New</option>
            <option value="Acknowledged">Acknowledged</option>
            <option value="Resolved">Resolved</option>
          </select>
          <button className="secondary" onClick={() => void load()}>Refresh</button>
        </div>
      </div>

      {error && <div className="error-text" style={{ marginBottom: '0.75rem' }}>{error}</div>}

      <div className="card">
        <h3 style={{ marginTop: 0 }}>Active &amp; Recent Alerts</h3>
        <table>
          <thead>
            <tr>
              <th>Time</th>
              <th>Event</th>
              <th>Severity</th>
              <th>Status</th>
              <th>Title</th>
              <th>Message</th>
              <th>Actions</th>
            </tr>
          </thead>
          <tbody>
            {alerts.map((a) => (
              <tr key={a.id}>
                <td>{new Date(a.createdAtUtc).toLocaleString()}</td>
                <td>{a.eventType}</td>
                <td><StatusBadge label={a.severity} /></td>
                <td><StatusBadge label={a.status} /></td>
                <td><strong>{a.title}</strong></td>
                <td>{a.message}</td>
                <td>
                  {canOperate && (
                    <div className="row">
                      {a.status === 'New' && (
                        <button className="secondary" onClick={() => void acknowledge(a.id)}>Ack</button>
                      )}
                      {a.status !== 'Resolved' && (
                        <button onClick={() => void resolve(a.id)}>Resolve</button>
                      )}
                    </div>
                  )}
                </td>
              </tr>
            ))}
            {alerts.length === 0 && (
              <tr><td colSpan={7}>No alerts recorded.</td></tr>
            )}
          </tbody>
        </table>
      </div>

      <div className="card">
        <h3 style={{ marginTop: 0 }}>Alert Rules</h3>
        {isAdmin && (
          <div style={{ marginBottom: '1rem' }}>
            <div className="row" style={{ marginBottom: '0.5rem' }}>
              <input placeholder="Rule name" value={ruleName} onChange={(e) => setRuleName(e.target.value)} />
              <select value={eventType} onChange={(e) => setEventType(e.target.value)}>
                {EVENT_TYPES.map((t) => <option key={t} value={t}>{t}</option>)}
              </select>
              <select value={channelType} onChange={(e) => {
                const val = e.target.value;
                setChannelType(val);
                if (val === 'Email') setTargetConfig('{"to":"ops@example.invalid"}');
                else if (val === 'Webhook') setTargetConfig('{"url":"https://example.invalid/webhook"}');
                else setTargetConfig('{}');
              }}>
                {CHANNEL_TYPES.map((c) => <option key={c} value={c}>{c}</option>)}
              </select>
              <button onClick={() => void createRule()}>Add Rule</button>
            </div>
            <input
              style={{ width: '100%' }}
              placeholder='Target config JSON (e.g. {"url":"..."} or {"to":"ops@example.com"})'
              value={targetConfig}
              onChange={(e) => setTargetConfig(e.target.value)}
            />
          </div>
        )}
        <table>
          <thead>
            <tr>
              <th>Name</th>
              <th>Event</th>
              <th>Channel</th>
              <th>Target Config</th>
              <th>Enabled</th>
              <th></th>
            </tr>
          </thead>
          <tbody>
            {rules.map((r) => (
              <tr key={r.id}>
                <td><strong>{r.name}</strong></td>
                <td>{r.eventType}</td>
                <td>{r.channelType}</td>
                <td><code>{r.targetConfigJson}</code></td>
                <td>{r.isEnabled ? 'Yes' : 'No'}</td>
                <td>
                  {isAdmin && (
                    <button className="danger" onClick={() => void deleteRule(r.id)}>Delete</button>
                  )}
                </td>
              </tr>
            ))}
            {rules.length === 0 && (
              <tr><td colSpan={6}>No alert rules configured. (In-app alerts are always captured.)</td></tr>
            )}
          </tbody>
        </table>
      </div>
    </div>
  );
}
