import { useEffect, useState } from 'react';
import { fetchJson } from '../../api/client';

interface SecretDto { id: string; key: string; description: string; value: string; }
interface PgpKeyDto { id: string; name: string; fingerprint: string; keyType: string; }

export function SecretsAndPgpPage() {
  const [secrets, setSecrets] = useState<SecretDto[]>([]);
  const [keys, setKeys] = useState<PgpKeyDto[]>([]);
  const [secretKey, setSecretKey] = useState('');
  const [secretVal, setSecretVal] = useState('');
  const [keyName, setKeyName] = useState('');
  const [keyType, setKeyType] = useState('Public');
  const [keyMaterial, setKeyMaterial] = useState('');

  async function load() {
    setSecrets(await fetchJson<SecretDto[]>('/api/secrets'));
    setKeys(await fetchJson<PgpKeyDto[]>('/api/pgp-keys'));
  }

  useEffect(() => {
    let active = true;
    void Promise.all([
      fetchJson<SecretDto[]>('/api/secrets'),
      fetchJson<PgpKeyDto[]>('/api/pgp-keys'),
    ]).then(([s, k]) => {
      if (!active) return;
      setSecrets(s);
      setKeys(k);
    });
    return () => { active = false; };
  }, []);

  async function saveSecret() {
    if (!secretKey || !secretVal) return;
    await fetchJson('/api/secrets', { method: 'POST', body: JSON.stringify({ key: secretKey, value: secretVal }) });
    setSecretKey('');
    setSecretVal('');
    await load();
  }

  async function importKey() {
    if (!keyName || !keyMaterial) return;
    await fetchJson('/api/pgp-keys', { method: 'POST', body: JSON.stringify({ name: keyName, keyType, keyMaterial }) });
    setKeyName('');
    setKeyMaterial('');
    await load();
  }

  return (
    <div className="grid-2">
      <div className="card">
        <h2>Encrypted Secrets</h2>
        <div className="row" style={{ marginBottom: '0.75rem' }}>
          <input placeholder="Key" value={secretKey} onChange={(e) => setSecretKey(e.target.value)} />
          <input type="password" placeholder="Secret value" value={secretVal} onChange={(e) => setSecretVal(e.target.value)} />
          <button onClick={() => void saveSecret()}>Save</button>
        </div>
        <table>
          <thead><tr><th>Key</th><th>Value</th></tr></thead>
          <tbody>
            {secrets.map((s) => <tr key={s.id}><td>{s.key}</td><td>{s.value}</td></tr>)}
          </tbody>
        </table>
      </div>

      <div className="card">
        <h2>PGP Keyring</h2>
        <div className="row" style={{ marginBottom: '0.75rem' }}>
          <input placeholder="Key name" value={keyName} onChange={(e) => setKeyName(e.target.value)} />
          <select value={keyType} onChange={(e) => setKeyType(e.target.value)}>
            <option value="Public">Public</option>
            <option value="Private">Private</option>
          </select>
        </div>
        <textarea rows={3} style={{ width: '100%', marginBottom: '0.5rem' }} placeholder="ASCII-armored PGP key..." value={keyMaterial} onChange={(e) => setKeyMaterial(e.target.value)} />
        <button onClick={() => void importKey()}>Import Key</button>
        <table style={{ marginTop: '0.75rem' }}>
          <thead><tr><th>Name</th><th>Type</th><th>Fingerprint</th></tr></thead>
          <tbody>
            {keys.map((k) => <tr key={k.id}><td>{k.name}</td><td>{k.keyType}</td><td>{k.fingerprint}</td></tr>)}
          </tbody>
        </table>
      </div>
    </div>
  );
}
