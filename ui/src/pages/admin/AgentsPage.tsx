import { useCallback, useEffect, useState } from 'react';
import { fetchJson, type AgentDto, type AgentEnvironmentDto } from '../../api/client';
import { useAuth } from '../../auth/AuthContext';
import { StatusBadge } from '../../components/StatusBadge';

const ALL_STEP_TYPES = [
  'echo',
  'python',
  'nodejs',
  'csharp',
  'powershell',
  'cmd',
  'bash',
  'shell',
  'database',
  'etl',
  'rules',
  'rest_api',
  'sftp',
  'ftp',
  's3',
  'azure_blob',
  'pgp_encrypt',
  'pgp_decrypt',
  'zip_extract',
];

export function AgentsPage() {
  const { hasRole } = useAuth();
  const isAdmin = hasRole('Admin');

  const [agents, setAgents] = useState<AgentDto[]>([]);
  const [selectedAgent, setSelectedAgent] = useState<AgentDto | null>(null);
  const [agentEnvs, setAgentEnvs] = useState<AgentEnvironmentDto[]>([]);
  const [showAddForm, setShowAddForm] = useState(false);

  // Add Agent form
  const [newName, setNewName] = useState('');
  const [newHost, setNewHost] = useState('');
  const [newOs, setNewOs] = useState('Linux');
  const [newArch, setNewArch] = useState('X64');
  const [newCoLocated, setNewCoLocated] = useState(false);
  const [newQueues, setNewQueues] = useState('default');
  const [newStepTypes, setNewStepTypes] = useState<string[]>(['echo', 'python', 'bash', 'database', 'etl']);

  // Provisioning form (inside clicked agent detail)
  const [runtime, setRuntime] = useState('python');
  const [workspaceName, setWorkspaceName] = useState('analytics-env');
  const [version, setVersion] = useState('net11.0');
  const [manifestContent, setManifestContent] = useState('');
  const [provResult, setProvResult] = useState('');
  const [error, setError] = useState('');

  const loadAgents = useCallback(async () => {
    try {
      const data = await fetchJson<AgentDto[]>('/api/agents');
      setAgents(data);
    } catch (e) {
      setError(String(e));
    }
  }, []);

  const loadEnvironments = useCallback(async (agentId: string) => {
    try {
      const envs = await fetchJson<AgentEnvironmentDto[]>(`/api/agents/${agentId}/environments`);
      setAgentEnvs(envs);
    } catch (e) {
      setError(String(e));
    }
  }, []);

  useEffect(() => {
    let active = true;
    void fetchJson<AgentDto[]>('/api/agents')
      .then((data) => { if (active) setAgents(data); })
      .catch((e) => { if (active) setError(String(e)); });
    return () => { active = false; };
  }, []);

  function openAgent(agent: AgentDto) {
    setSelectedAgent(agent);
    setProvResult('');
    setError('');
    void loadEnvironments(agent.id);
  }

  function toggleStepType(type: string) {
    setNewStepTypes((prev) => (prev.includes(type) ? prev.filter((t) => t !== type) : [...prev, type]));
  }

  async function addAgent() {
    if (!newName.trim()) return;
    setError('');
    try {
      const created = await fetchJson<AgentDto>('/api/agents', {
        method: 'POST',
        body: JSON.stringify({
          name: newName.trim(),
          hostName: newHost.trim() || newName.trim(),
          osPlatform: newOs,
          architecture: newArch,
          isCoLocated: newCoLocated,
          queues: newQueues.split(',').map((q) => q.trim()).filter(Boolean),
          supportedStepTypes: newStepTypes,
        }),
      });
      setNewName('');
      setNewHost('');
      setShowAddForm(false);
      await loadAgents();
      openAgent(created);
    } catch (e) {
      setError(String(e));
    }
  }

  async function drain(id: string) {
    await fetchJson(`/api/agents/${id}/drain`, { method: 'POST' });
    await loadAgents();
    if (selectedAgent?.id === id) setSelectedAgent({ ...selectedAgent, status: 'Draining' });
  }

  async function activate(id: string) {
    await fetchJson(`/api/agents/${id}/activate`, { method: 'POST' });
    await loadAgents();
    if (selectedAgent?.id === id) setSelectedAgent({ ...selectedAgent, status: 'Online' });
  }

  async function removeAgent(id: string) {
    await fetchJson(`/api/agents/${id}`, { method: 'DELETE' });
    setSelectedAgent(null);
    await loadAgents();
  }

  async function provision() {
    if (!selectedAgent || !workspaceName.trim()) return;
    setProvResult('Provisioning environment...');
    setError('');
    try {
      const fileName = runtime === 'python' ? 'requirements.txt' : runtime === 'nodejs' ? 'package.json' : 'Program.cs';
      const res = await fetchJson<unknown>(`/api/agents/${selectedAgent.id}/provision`, {
        method: 'POST',
        body: JSON.stringify({
          runtime,
          workspaceName: workspaceName.trim(),
          version: runtime === 'csharp' ? version : null,
          files: { [fileName]: manifestContent },
        }),
      });
      setProvResult(JSON.stringify(res, null, 2));
      await loadEnvironments(selectedAgent.id);
    } catch (e) {
      setError(String(e));
      setProvResult('');
    }
  }

  return (
    <div>
      <div className="row" style={{ justifyContent: 'space-between', marginBottom: '0.75rem' }}>
        <h2 style={{ margin: 0 }}>Execution Agents</h2>
        {isAdmin && (
          <button onClick={() => setShowAddForm((v) => !v)}>
            {showAddForm ? 'Close Form' : '+ Add Agent'}
          </button>
        )}
      </div>

      {error && <div className="error-text" style={{ marginBottom: '0.75rem' }}>{error}</div>}

      {showAddForm && (
        <div className="card">
          <h3 style={{ marginTop: 0 }}>Register / Add Multi-Type Agent</h3>
          <div className="row" style={{ marginBottom: '0.75rem' }}>
            <input placeholder="Agent Name (e.g. win-etl-01)" value={newName} onChange={(e) => setNewName(e.target.value)} />
            <input placeholder="Host Name" value={newHost} onChange={(e) => setNewHost(e.target.value)} />
            <select value={newOs} onChange={(e) => setNewOs(e.target.value)}>
              <option value="Linux">Linux</option>
              <option value="Windows">Windows</option>
            </select>
            <select value={newArch} onChange={(e) => setNewArch(e.target.value)}>
              <option value="X64">X64</option>
              <option value="Arm64">Arm64</option>
            </select>
            <input placeholder="Queues (comma-separated)" value={newQueues} onChange={(e) => setNewQueues(e.target.value)} />
            <label className="row" style={{ gap: '0.3rem', fontSize: '0.85rem' }}>
              <input type="checkbox" checked={newCoLocated} onChange={(e) => setNewCoLocated(e.target.checked)} />
              Co-Located
            </label>
          </div>
          <div style={{ marginBottom: '0.75rem' }}>
            <div style={{ fontSize: '0.8rem', fontWeight: 600, marginBottom: '0.35rem', color: '#4b5563' }}>
              Supported Step Types (a single agent can execute multiple types):
            </div>
            <div className="row" style={{ gap: '0.6rem' }}>
              {ALL_STEP_TYPES.map((t) => (
                <label key={t} style={{ fontSize: '0.82rem', display: 'flex', alignItems: 'center', gap: '0.25rem' }}>
                  <input type="checkbox" checked={newStepTypes.includes(t)} onChange={() => toggleStepType(t)} />
                  {t}
                </label>
              ))}
            </div>
          </div>
          <button onClick={() => void addAgent()}>Save Agent</button>
        </div>
      )}

      <div className="card">
        <table>
          <thead>
            <tr><th>Name</th><th>Host</th><th>OS / Arch</th><th>Mode</th><th>Status</th><th>Last Heartbeat</th></tr>
          </thead>
          <tbody>
            {agents.map((a) => (
              <tr
                key={a.id}
                onClick={() => openAgent(a)}
                style={{ cursor: 'pointer', background: selectedAgent?.id === a.id ? '#eff6ff' : undefined }}
              >
                <td><strong>{a.name}</strong></td>
                <td>{a.hostName}</td>
                <td>{a.osPlatform} / {a.architecture}</td>
                <td>{a.isCoLocated ? 'Co-Located' : 'Distributed'}</td>
                <td><StatusBadge label={a.status} /></td>
                <td>{a.lastHeartbeatUtc ? new Date(a.lastHeartbeatUtc).toLocaleString() : '—'}</td>
              </tr>
            ))}
            {agents.length === 0 && (
              <tr><td colSpan={6}>No agents registered yet. Start Scheduler.Agent or click &ldquo;+ Add Agent&rdquo;.</td></tr>
            )}
          </tbody>
        </table>
      </div>

      {selectedAgent && (
        <div className="card">
          <div className="row" style={{ justifyContent: 'space-between', marginBottom: '0.75rem' }}>
            <div>
              <h3 style={{ margin: 0 }}>{selectedAgent.name}</h3>
              <div style={{ fontSize: '0.8rem', color: '#6b7280' }}>
                ID: <code>{selectedAgent.id}</code> | {selectedAgent.osPlatform} / {selectedAgent.architecture} | Queues: {selectedAgent.queuesJson}
              </div>
            </div>
            {isAdmin && (
              <div className="row">
                {selectedAgent.status === 'Draining'
                  ? <button onClick={() => void activate(selectedAgent.id)}>Activate</button>
                  : <button className="secondary" onClick={() => void drain(selectedAgent.id)}>Drain</button>}
                <button className="danger" onClick={() => void removeAgent(selectedAgent.id)}>Delete Agent</button>
              </div>
            )}
          </div>

          <h4>Capabilities &amp; Supported Step Types</h4>
          <pre className="code-box" style={{ marginBottom: '1rem' }}>{selectedAgent.capabilitiesJson}</pre>

          <h4>Provisioned Environments for {selectedAgent.name}</h4>
          <table style={{ marginBottom: '1rem' }}>
            <thead><tr><th>Display Name (Prefixed)</th><th>Runtime</th><th>Status</th><th>Workspace</th></tr></thead>
            <tbody>
              {agentEnvs.map((env) => (
                <tr key={env.id}>
                  <td><strong>{env.displayName}</strong></td>
                  <td>{env.runtime}{env.version ? ` (${env.version})` : ''}</td>
                  <td><StatusBadge label={env.status} /></td>
                  <td><code>{env.workspacePath}</code></td>
                </tr>
              ))}
              {agentEnvs.length === 0 && <tr><td colSpan={4}>No environments provisioned on this agent yet.</td></tr>}
            </tbody>
          </table>

          {isAdmin && (
            <div style={{ borderTop: '1px solid #e5e7eb', paddingTop: '1rem' }}>
              <h4 style={{ marginTop: 0 }}>Provision New Environment on {selectedAgent.name}</h4>
              <div style={{ fontSize: '0.8rem', color: '#4b5563', marginBottom: '0.5rem' }}>
                Will be saved as: <strong>{selectedAgent.name} / {workspaceName || '<env-name>'}</strong>
              </div>
              <div className="row" style={{ marginBottom: '0.5rem' }}>
                <select value={runtime} onChange={(e) => setRuntime(e.target.value)}>
                  <option value="python">Python (venv + pip)</option>
                  <option value="nodejs">Node.js (npm install)</option>
                  <option value="csharp">C# (dotnet restore)</option>
                </select>
                {runtime === 'csharp' && (
                  <select value={version} onChange={(e) => setVersion(e.target.value)}>
                    <option value="net10.0">net10.0</option>
                    <option value="net11.0">net11.0</option>
                  </select>
                )}
                <input placeholder="Environment name" value={workspaceName} onChange={(e) => setWorkspaceName(e.target.value)} />
                <button onClick={() => void provision()}>Provision Environment</button>
              </div>
              <textarea
                rows={4}
                style={{ width: '100%' }}
                placeholder={runtime === 'python' ? 'Paste requirements.txt...' : runtime === 'nodejs' ? 'Paste package.json...' : 'Paste Program.cs...'}
                value={manifestContent}
                onChange={(e) => setManifestContent(e.target.value)}
              />
              {provResult && <pre className="code-box" style={{ marginTop: '0.75rem' }}>{provResult}</pre>}
            </div>
          )}
        </div>
      )}
    </div>
  );
}
