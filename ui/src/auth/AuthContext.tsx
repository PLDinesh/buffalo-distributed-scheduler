import { createContext, useContext, useEffect, useState, type ReactNode } from 'react';
import { fetchJson, getAuthToken, setAuthToken } from '../api/client';

export interface AuthUser {
  userId: string;
  username: string;
  displayName: string;
  authProvider: string;
  roles: string[];
}

interface AuthContextValue {
  user: AuthUser | null;
  loading: boolean;
  login: (username: string, password: string, provider: string) => Promise<void>;
  logout: () => void;
  hasRole: (role: string) => boolean;
}

const AuthContext = createContext<AuthContextValue | null>(null);

export function AuthProvider({ children }: { children: ReactNode }) {
  const [user, setUser] = useState<AuthUser | null>(null);
  const [loading, setLoading] = useState<boolean>(() => Boolean(getAuthToken()));

  useEffect(() => {
    const onUnauthorized = () => setUser(null);
    window.addEventListener('scheduler:unauthorized', onUnauthorized);

    const token = getAuthToken();
    if (!token) {
      return () => window.removeEventListener('scheduler:unauthorized', onUnauthorized);
    }

    fetchJson<AuthUser>('/api/auth/me')
      .then((me) => {
        localStorage.setItem('scheduler_user', JSON.stringify(me));
        setUser(me);
      })
      .catch(() => {
        setAuthToken(null);
        localStorage.removeItem('scheduler_user');
        setUser(null);
      })
      .finally(() => setLoading(false));

    return () => window.removeEventListener('scheduler:unauthorized', onUnauthorized);
  }, []);

  async function login(username: string, password: string, provider: string) {
    const res = await fetchJson<{ token: string; user: AuthUser }>('/api/auth/login', {
      method: 'POST',
      body: JSON.stringify({ username, password, provider }),
    });
    setAuthToken(res.token);
    localStorage.setItem('scheduler_user', JSON.stringify(res.user));
    setUser(res.user);
  }

  function logout() {
    setAuthToken(null);
    localStorage.removeItem('scheduler_user');
    setUser(null);
  }

  function hasRole(role: string) {
    return user?.roles.some((r) => r.toLowerCase() === role.toLowerCase()) ?? false;
  }

  return (
    <AuthContext.Provider value={{ user, loading, login, logout, hasRole }}>
      {children}
    </AuthContext.Provider>
  );
}

// eslint-disable-next-line react-refresh/only-export-components
export function useAuth(): AuthContextValue {
  const ctx = useContext(AuthContext);
  if (!ctx) throw new Error('useAuth must be used inside AuthProvider');
  return ctx;
}
