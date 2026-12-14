import { requestApi } from './catalogApi'

export type Session = {
  id: string
  status: 'Pending' | 'Provisioning' | 'Ready' | 'Failed' | 'Ended'
  expiresAtUtc: string
  failureReason: string | null
  connectionUrl: string | null
}

export async function startOrResumeSession(gameId: string, requestKey: string): Promise<Session> {
  const active = await requestApi(`/api/gaming/sessions/active?${new URLSearchParams({ gameId })}`, { cache: 'no-store' })
  if (active.status !== 204) return active.json()
  const created = await requestApi('/api/gaming/sessions/', {
    method: 'POST',
    headers: { 'Content-Type': 'application/json', 'Idempotency-Key': requestKey },
    body: JSON.stringify({ gameId }),
  })
  return created.json()
}

export function getDesktopUrl(value: string | null | undefined): string | null {
  if (!value) return null
  try {
    const url = new URL(value)
    return ['http:', 'https:'].includes(url.protocol) && !url.username && !url.password ? url.href : null
  } catch {
    return null
  }
}
