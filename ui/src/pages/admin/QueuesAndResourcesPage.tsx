import { useCallback, useEffect, useState } from 'react';
import { fetchJson } from '../../api/client';
import { useAuth } from '../../auth/AuthContext';
import { StatusBadge } from '../../components/StatusBadge';

interface QueueDto {
  id: string;
  name: string;
  description: string;
  state: string;
  maxConcurrency: number;
  dispatchStrategy: string;
  activeSteps: number;
  waitingSteps: number;
}

interface ResourceDto {
  id: string;
  name: string;
  description: string;
  totalUnits: number;
  allocatedUnits: number;
}

export function QueuesAndResourcesPage() {
  const { hasRole } = useAuth();
  const isAdmin = hasRole('Admin');
  const canOperate = isAdmin || hasRole('Operator');

  const [queues, setQueues] = useState<QueueDto[]>([]);
  const [resources, setResources] = useState<ResourceDto[]>([]);
  const [error, setError] = useState('');

  const [qName, setQName] = useState('');
  const [qMax, setQMax] = useState(10);
  const [qStrategy, setQStrategy] = useState('RoundRobin');

  const [rName, setRName] = useState('');
  const [rUnits, setRUnits] = useState(2);

  const load = useCallback(async () => {
    try {
      const [q, r] = await Promise.all([
        fetchJson<QueueDto[]>('/api/queues'),
        fetchJson<ResourceDto[]>('/api/resources'),
      ]);
      setQueues(q);
      setResources(r);
    } catch (e) {
      setError(String(e));
    }
  }, []);

  useEffect(() => {
    let active = true;
    void Promise.all([
      fetchJson<QueueDto[]>('/api/queues'),
      fetchJson<ResourceDto[]>('/api/resources'),
    ])
      .then(([q, r]) => {
        if (!active) return;
        setQueues(q);
        setResources(r);
      })
      .catch((e) => { if (active) setError(String(e)); });
    return () => { active = false; };
  }, []);

  async function addQueue() {
    if (!qName.trim()) return;
    setError('');
    try {
      await fetchJson('/api/queues', {
        method: 'POST',
        body: JSON.stringify({ name: qName.trim(), maxConcurrency: qMax, dispatchStrategy: qStrategy }),
      });
      setQName('');
      await load();
    } catch (e) {
      setError(String(e));
    }
  }

  async function setQueueState(id: string, state: string) {
    await fetchJson(`/api/queues/${id}/state`, { method: 'POST', body: JSON.stringify({ state }) });
    await load();
  }

  async function addResource() {
    if (!rName.trim()) return;
    setError('');
    try {
      await fetchJson('/api/resources', {
        method: 'POST',
        body: JSON.stringify({ name: rName.trim(), totalUnits: rUnits }),
      });
      setRName('');
      await load();
    } catch (e) {
      setError(String(e));
    }
  }

  async function deleteResource(id: string) {
    await fetchJson(`/api/resources/${id}`, { method: 'DELETE' });
    await load();
  }

  return (
    <div>
      <div className="row" style={{ justifyContent: 'space-between', marginBottom: '0.75rem' }}>
        <h2 style={{ margin: 0 }}>Queues &amp; Resource Locks</h2>
        <button className="secondary" onClick={() => void load()}>Refresh</button>
      </div>
      {error && <div className="error-text" style={{ marginBottom: '0.75rem' }}>{error}</div>}

      <div className="card">
        <h3 style={{ marginTop: 0 }}>Execution Queues</h3>
        {isAdmin && (
          <div className="row" style={{ marginBottom: '0.75rem' }}>
            <input placeholder="Queue name" value={qName} onChange={(e) => setQName(e.target.value)} />
            <input type="number" min={1} style={{ width: 110 }} value={qMax} onChange={(e) => setQMax(Number(e.target.value) || 1)} title="Max concurrency" />
            <select value={qStrategy} onChange={(e) => setQStrategy(e.target.value)}>
              <option value="RoundRobin">RoundRobin</option>
              <option value="LeastBusy">LeastBusy</option>
            </select>
            <button onClick={() => void addQueue()}>Add Queue</button>
          </div>
        )}
        <table>
          <thead>
            <tr>
              <th>Name</th>
              <th>State</th>
              <th>Strategy</th>
              <th>Concurrency</th>
              <th>Active</th>
              <th>Waiting</th>
              <th>Actions</th>
            </tr>
          </thead>
          <tbody>
            {queues.map((q) => (
              <tr key={q.id}>
                <td><strong>{q.name}</strong></td>
                <td><StatusBadge label={q.state} /></td>
                <td>{q.dispatchStrategy}</td>
                <td>{q.maxConcurrency}</td>
                <td>{q.activeSteps}</td>
                <td>{q.waitingSteps}</td>
                <td>
                  {canOperate && (
                    <div className="row">
                      {q.state !== 'Active' && <button className="secondary" onClick={() => void setQueueState(q.id, 'Active')}>Resume</button>}
                      {q.state !== 'Paused' && <button className="secondary" onClick={() => void setQueueState(q.id, 'Paused')}>Pause</button>}
                      {q.state !== 'Closed' && <button className="danger" onClick={() => void setQueueState(q.id, 'Closed')}>Close</button>}
                    </div>
                  )}
                </td>
              </tr>
            ))}
            {queues.length === 0 && <tr><td colSpan={7}>No managed queues defined.</td></tr>}
          </tbody>
        </table>
      </div>

      <div className="card">
        <h3 style={{ marginTop: 0 }}>Named Resource Locks</h3>
        {isAdmin && (
          <div className="row" style={{ marginBottom: '0.75rem' }}>
            <input placeholder="Resource name (e.g. erp_db_slots)" value={rName} onChange={(e) => setRName(e.target.value)} />
            <input type="number" min={1} style={{ width: 110 }} value={rUnits} onChange={(e) => setRUnits(Number(e.target.value) || 1)} title="Total units" />
            <button onClick={() => void addResource()}>Add Resource</button>
          </div>
        )}
        <table>
          <thead>
            <tr>
              <th>Name</th>
              <th>Allocated</th>
              <th>Total Units</th>
              <th>Available</th>
              <th></th>
            </tr>
          </thead>
          <tbody>
            {resources.map((r) => (
              <tr key={r.id}>
                <td><strong>{r.name}</strong></td>
                <td>{r.allocatedUnits}</td>
                <td>{r.totalUnits}</td>
                <td>{Math.max(0, r.totalUnits - r.allocatedUnits)}</td>
                <td>
                  {isAdmin && (
                    <button className="danger" onClick={() => void deleteResource(r.id)}>Delete</button>
                  )}
                </td>
              </tr>
            ))}
            {resources.length === 0 && <tr><td colSpan={5}>No resource locks defined.</td></tr>}
          </tbody>
        </table>
      </div>
    </div>
  );
}
