import { settings } from './config'
import { apiToken, LoginRequired } from './auth'

export async function api<T>(path: string, init: RequestInit = {}): Promise<T> {
  const token = await apiToken()
  const response = await fetch(settings.apiUrl.replace(/\/$/, '') + path, {
    ...init,
    headers: {
      ...(init.body ? { 'Content-Type': 'application/json' } : {}),
      ...(token ? { Authorization: `Bearer ${token}` } : {}),
    },
  })
  if (response.status === 401) throw new LoginRequired()
  if (!response.ok) {
    const body = await response.json().catch(() => null)
    throw new Error(body?.error ?? `Error ${response.status}`)
  }
  return response.json()
}

export const post = <T>(path: string, body: unknown, signal?: AbortSignal) =>
  api<T>(path, { method: 'POST', body: JSON.stringify(body), signal })
