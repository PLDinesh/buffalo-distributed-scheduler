import { useState } from 'react';
import { BrowserRouter, NavLink, Navigate, Route, Routes } from 'react-router-dom';
import { AuthProvider, useAuth } from './auth/AuthContext';
import { AgentsPage } from './pages/admin/AgentsPage';
import { AlertsPage } from './pages/admin/AlertsPage';
import { CalendarsPage } from './pages/admin/CalendarsPage';
import { QueuesAndResourcesPage } from './pages/admin/QueuesAndResourcesPage';
import { SecretsAndPgpPage } from './pages/admin/SecretsAndPgpPage';
import { UsersRbacPage } from './pages/admin/UsersRbacPage';
import { ConnectionsPage } from './pages/workflows/ConnectionsPage';
import { EtlAndRulesPage } from './pages/workflows/EtlAndRulesPage';
import { RunsConsolePage } from './pages/workflows/RunsConsolePage';
import { WorkflowsPage } from './pages/workflows/WorkflowsPage';
import './styles/app.css';

function LoginView() {
  const { login } = useAuth();
  const [username, setUsername] = useState('admin');
  const [password, setPassword] = useState('');
  const [provider, setProvider] = useState('Local');
  const [error, setError] = useState('');
  const [submitting, setSubmitting] = useState(false);

  async function handleSubmit(e: React.FormEvent) {
    e.preventDefault();
    setError('');
    setSubmitting(true);
    try {
      await login(username, password, provider);
    } catch (err) {
      setError(String(err));
    } finally {
      setSubmitting(false);
    }
  }

  return (
    <div style={{ minHeight: '100vh', display: 'flex', alignItems: 'center', justifyContent: 'center', background: '#111827' }}>
      <div style={{ width: '100%', maxWidth: 400 }} className="card">
        <h2 style={{ marginTop: 0, marginBottom: '0.25rem' }}>Distributed Job Scheduler</h2>
        <p style={{ marginTop: 0, color: '#6b7280', fontSize: '0.875rem' }}>Sign in to manage workflows, runs, and agents.</p>
        <form onSubmit={(e) => void handleSubmit(e)} style={{ display: 'flex', flexDirection: 'column', gap: '0.75rem' }}>
          <input placeholder="Username" value={username} onChange={(e) => setUsername(e.target.value)} required autoFocus />
          <input type="password" placeholder="Password" value={password} onChange={(e) => setPassword(e.target.value)} required />
          <select value={provider} onChange={(e) => setProvider(e.target.value)}>
            <option value="Local">Local Account</option>
            <option value="Ldap">Active Directory / LDAP</option>
          </select>
          {error && <div className="error-text">{error}</div>}
          <button type="submit" disabled={submitting}>{submitting ? 'Signing In...' : 'Sign In'}</button>
        </form>
      </div>
    </div>
  );
}

function AppShell() {
  const { user, loading, logout, hasRole } = useAuth();

  if (loading) {
    return <div style={{ padding: '3rem', textAlign: 'center', color: '#6b7280' }}>Validating session...</div>;
  }

  if (!user) {
    return <LoginView />;
  }

  const isAdmin = hasRole('Admin');

  return (
    <div className="layout">
      <aside className="sidebar">
        <h1>Job Scheduler</h1>
        <div className="nav-group">Workflows</div>
        <NavLink className="nav-link" to="/" end>Workflows &amp; DAGs</NavLink>
        <NavLink className="nav-link" to="/runs">Runs Console</NavLink>
        <NavLink className="nav-link" to="/alerts">Alerts</NavLink>
        <NavLink className="nav-link" to="/connections">Connections</NavLink>
        <NavLink className="nav-link" to="/etl-rules">ETL &amp; Rules</NavLink>

        <div className="nav-group">Administration</div>
        <NavLink className="nav-link" to="/admin/agents">Agents</NavLink>
        <NavLink className="nav-link" to="/admin/queues">Queues &amp; Locks</NavLink>
        <NavLink className="nav-link" to="/admin/calendars">Calendars</NavLink>
        {isAdmin && (
          <>
            <NavLink className="nav-link" to="/admin/users">Users &amp; RBAC</NavLink>
            <NavLink className="nav-link" to="/admin/secrets">Secrets &amp; PGP</NavLink>
          </>
        )}

        <div style={{ marginTop: 'auto', padding: '0.75rem 0.5rem 0', borderTop: '1px solid #1f2937' }}>
          <div style={{ fontSize: '0.8rem', marginBottom: '0.4rem', color: '#f3f4f6' }}>
            {user.displayName || user.username}
          </div>
          <div style={{ fontSize: '0.7rem', marginBottom: '0.6rem', color: '#9ca3af' }}>
            {user.roles.join(', ')}
          </div>
          <button className="secondary" style={{ width: '100%' }} onClick={logout}>Sign Out</button>
        </div>
      </aside>
      <main className="main">
        <Routes>
          <Route path="/" element={<WorkflowsPage />} />
          <Route path="/runs" element={<RunsConsolePage />} />
          <Route path="/alerts" element={<AlertsPage />} />
          <Route path="/connections" element={<ConnectionsPage />} />
          <Route path="/etl-rules" element={<EtlAndRulesPage />} />
          <Route path="/admin/agents" element={<AgentsPage />} />
          <Route path="/admin/queues" element={<QueuesAndResourcesPage />} />
          <Route path="/admin/calendars" element={<CalendarsPage />} />
          <Route path="/admin/users" element={isAdmin ? <UsersRbacPage /> : <Navigate to="/" replace />} />
          <Route path="/admin/secrets" element={isAdmin ? <SecretsAndPgpPage /> : <Navigate to="/" replace />} />
          <Route path="*" element={<Navigate to="/" replace />} />
        </Routes>
      </main>
    </div>
  );
}

export function App() {
  return (
    <AuthProvider>
      <BrowserRouter>
        <AppShell />
      </BrowserRouter>
    </AuthProvider>
  );
}
