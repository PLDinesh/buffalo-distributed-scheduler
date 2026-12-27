import { useEffect, useState } from 'react';
import { fetchJson, type ConnectionTestResultDto } from '../../api/client';
import { StatusBadge } from '../../components/StatusBadge';

interface ConnectionDto {
  id: string;
  name: string;
  connectionType: string;
  createdAtUtc: string;
}

const TEMPLATES: Record<string, string> = {
  'db:postgresql': '{"connectionString":"Host=localhost;Port=5432;Database=scheduler;Username=scheduler;Password=change_me_local_dev"}',
  'db:sqlserver': '{"connectionString":"Server=localhost,1433;Database=master;User Id=sa;Password=change_me;TrustServerCertificate=True"}',
  'db:mysql': '{"connectionString":"Server=localhost;Port=3306;Database=mysql;Uid=root;Pwd=change_me"}',
  'db:oracle': '{"connectionString":"Data Source=localhost:1521/ORCLPDB1;User Id=system;Password=change_me"}',
  'transfer:sftp': '{"host":"localhost","port":22,"username":"sftpuser","password":""}',
  'transfer:ftp': '{"host":"localhost","port":21,"username":"ftpuser","password":"","useTls":false,"passive":true}',
  'transfer:s3': '{"bucket":"my-bucket","region":"us-east-1","serviceUrl":"","accessKey":"","secretKey":""}',
  'transfer:azure_blob': '{"connectionString":"","container":"my-container"}',
  rest: '{"baseUrl":"https://httpbin.org/status/200"}',
};

export function ConnectionsPage() {
  const [connections, setConnections] = useState<ConnectionDto[]>([]);
  const [name, setName] = useState('');
  const [connType, setConnType] = useState('db:postgresql');
  const [configJson, setConfigJson] = useState(TEMPLATES['db:postgresql']);
  const [formTestResult, setFormTestResult] = useState<ConnectionTestResultDto | null>(null);
  const [rowTestResults, setRowTestResults] = useState<Record<string, ConnectionTestResultDto>>({});
  const [testing, setTesting] = useState(false);

  async function load() {
    setConnections(await fetchJson<ConnectionDto[]>('/api/connections'));
  }

  useEffect(() => {
    let active = true;
    void fetchJson<ConnectionDto[]>('/api/connections').then((data) => {
      if (active) setConnections(data);
    });
    return () => { active = false; };
  }, []);

  async function create() {
    if (!name) return;
    await fetchJson('/api/connections', {
      method: 'POST',
      body: JSON.stringify({ name, connectionType: connType, configJson }),
    });
    setName('');
    setFormTestResult(null);
    await load();
  }

  async function testDraft() {
    setTesting(true);
    setFormTestResult(null);
    try {
      const res = await fetchJson<ConnectionTestResultDto>('/api/connections/test', {
        method: 'POST',
        body: JSON.stringify({ connectionType: connType, configJson }),
      });
      setFormTestResult(res);
    } finally {
      setTesting(false);
    }
  }

  async function testSaved(id: string) {
    const res = await fetchJson<ConnectionTestResultDto>(`/api/connections/${id}/test`, {
      method: 'POST',
    });
    setRowTestResults((prev) => ({ ...prev, [id]: res }));
  }

  async function remove(id: string) {
    await fetchJson(`/api/connections/${id}`, { method: 'DELETE' });
    await load();
  }

  return (
    <div>
      <h2>Connections</h2>
      <div className="card">
        <div className="row" style={{ marginBottom: '0.5rem' }}>
          <input placeholder="Connection name" value={name} onChange={(e) => setName(e.target.value)} />
          <select
            value={connType}
            onChange={(e) => {
              const t = e.target.value;
              setConnType(t);
              setConfigJson(TEMPLATES[t] ?? '{}');
              setFormTestResult(null);
            }}
          >
            <option value="db:sqlserver">SQL Server</option>
            <option value="db:mysql">MySQL</option>
            <option value="db:postgresql">PostgreSQL</option>
            <option value="db:oracle">Oracle</option>
            <option value="transfer:sftp">SFTP</option>
            <option value="transfer:ftp">FTP / FTPS</option>
            <option value="transfer:s3">AWS S3 (compatible)</option>
            <option value="transfer:azure_blob">Azure Blob Storage</option>
            <option value="rest">REST API</option>
          </select>
          <button className="secondary" disabled={testing} onClick={() => void testDraft()}>
            {testing ? 'Testing...' : 'Test Connection'}
          </button>
          <button onClick={() => void create()}>Save Connection</button>
        </div>
        <textarea rows={3} style={{ width: '100%' }} value={configJson} onChange={(e) => setConfigJson(e.target.value)} />
        {formTestResult && (
          <div style={{ marginTop: '0.6rem' }} className={formTestResult.success ? 'success-text' : 'error-text'}>
            <StatusBadge label={formTestResult.success ? 'Healthy' : 'Failed'} />{' '}
            <span>{formTestResult.latencyMs} ms</span> —{' '}
            {formTestResult.success ? formTestResult.details : formTestResult.error}
          </div>
        )}
      </div>

      <div className="card">
        <table>
          <thead><tr><th>Name</th><th>Type</th><th>Created</th><th>Test Result</th><th>Actions</th></tr></thead>
          <tbody>
            {connections.map((c) => {
              const r = rowTestResults[c.id];
              return (
                <tr key={c.id}>
                  <td><strong>{c.name}</strong></td>
                  <td>{c.connectionType}</td>
                  <td>{new Date(c.createdAtUtc).toLocaleString()}</td>
                  <td>
                    {r ? (
                      <span className={r.success ? 'success-text' : 'error-text'}>
                        <StatusBadge label={r.success ? 'Healthy' : 'Failed'} /> {r.latencyMs}ms — {r.success ? r.details : r.error}
                      </span>
                    ) : '—'}
                  </td>
                  <td>
                    <div className="row">
                      <button className="secondary" onClick={() => void testSaved(c.id)}>Test</button>
                      <button className="danger" onClick={() => void remove(c.id)}>Delete</button>
                    </div>
                  </td>
                </tr>
              );
            })}
            {connections.length === 0 && <tr><td colSpan={5}>No connections saved yet.</td></tr>}
          </tbody>
        </table>
      </div>
    </div>
  );
}
