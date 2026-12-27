import { useEffect, useState } from 'react';
import { fetchJson } from '../../api/client';

interface UserDto {
  id: string;
  username: string;
  displayName: string;
  email: string;
  authProvider: string;
  roles: string[];
}

export function UsersRbacPage() {
  const [users, setUsers] = useState<UserDto[]>([]);
  const [username, setUsername] = useState('');
  const [password, setPassword] = useState('');
  const [roleName, setRoleName] = useState('Operator');
  const [authProvider, setAuthProvider] = useState('Local');

  async function load() {
    setUsers(await fetchJson<UserDto[]>('/api/users'));
  }

  useEffect(() => {
    let active = true;
    void fetchJson<UserDto[]>('/api/users').then((data) => {
      if (active) setUsers(data);
    });
    return () => { active = false; };
  }, []);

  async function createUser() {
    if (!username) return;
    await fetchJson('/api/users', {
      method: 'POST',
      body: JSON.stringify({ username, password, roleName, authProvider }),
    });
    setUsername('');
    setPassword('');
    await load();
  }

  return (
    <div>
      <h2>Users &amp; RBAC</h2>
      <div className="card">
        <h3>Create User</h3>
        <div className="row">
          <input placeholder="Username" value={username} onChange={(e) => setUsername(e.target.value)} />
          <input type="password" placeholder="Password (Local)" value={password} onChange={(e) => setPassword(e.target.value)} />
          <select value={authProvider} onChange={(e) => setAuthProvider(e.target.value)}>
            <option value="Local">Local</option>
            <option value="Ldap">Active Directory / LDAP</option>
          </select>
          <select value={roleName} onChange={(e) => setRoleName(e.target.value)}>
            <option value="Admin">Admin</option>
            <option value="Operator">Operator</option>
            <option value="Viewer">Viewer</option>
          </select>
          <button onClick={() => void createUser()}>Add User</button>
        </div>
      </div>

      <div className="card">
        <table>
          <thead><tr><th>Username</th><th>Display Name</th><th>Provider</th><th>Roles</th></tr></thead>
          <tbody>
            {users.map((u) => (
              <tr key={u.id}>
                <td>{u.username}</td>
                <td>{u.displayName}</td>
                <td>{u.authProvider}</td>
                <td>{u.roles.join(', ')}</td>
              </tr>
            ))}
          </tbody>
        </table>
      </div>
    </div>
  );
}
