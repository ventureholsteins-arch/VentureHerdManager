const api = import.meta.env.VITE_API_URL as string
let wake: Promise<boolean> | undefined

// One probe per launch, shared by requests that encounter a cold database.
// No periodic keep-alive: Azure can still suspend idle SQL.
export function warmDatabase() {
  if (!wake) {
    wake = fetch(api.replace(/\/api\/?$/i, '/health/ready'), {
      cache: 'no-store', signal: AbortSignal.timeout(45000)
    }).then(response => response.ok).catch(() => false).finally(() => { wake = undefined })
  }
  return wake
}

export async function startupRead(url: string, init: RequestInit = {}): Promise<Response> {
  const deadline = Date.now() + 75000
  for (let attempt = 0; ; attempt++) {
    const remaining = deadline - Date.now()
    if (remaining <= 0) throw new Error('The herd database is still waking up. Try Refresh.')
    const response = await fetch(url, { ...init, signal: AbortSignal.timeout(remaining) })
    if (response.status !== 503 && response.status !== 500) return response
    if (response.status === 500 && !(await response.clone().text()).includes('database is waking up')) return response
    if (!await warmDatabase()) {
      await new Promise(resolve => setTimeout(resolve, Math.min(8000, 1500 * 2 ** attempt)))
    } else if (attempt > 0) {
      await new Promise(resolve => setTimeout(resolve, 1500))
    }
  }
}
