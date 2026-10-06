import { useCallback, useEffect, useRef, useState, type FormEvent } from 'react'
import { api, post } from './api'
import { login, LoginRequired } from './auth'
import { insideDynamics, settings } from './config'
import { loadSettings, readableConversationIds } from './dataverse'

type Mode = 'quick' | 'verified' | 'exhaustive'
type KeyCount = { key: string | null; count: number }
type Stats = { conversations: number; byMonth: KeyCount[]; byChannel: KeyCount[]; byQueue: KeyCount[] }
type Evidence = { seq: number; quote: string }
type Plan = { semanticQuery: string; keywords: string[]; dateFrom: string | null; dateTo: string | null; criteria: string }
type Result = {
  id: string; startedAt: string; channel: string | null; queue: string | null
  customerName: string | null; customerPhone: string | null; agentNames: string | null; hasAgent: boolean
  messageCount: number; score: number; confidence: number | null; reason: string | null
  evidence: Evidence[]; d365Url: string | null
}
type SearchResponse = {
  mode: Mode; plan: Plan | null; checked: number; discarded: number; failed: number; results: Result[]
  byMonth: Record<string, number>; promptTokens: number; completionTokens: number; elapsedMs: number
  hidden?: number
}
type Message = { seq: number; createdAt: string; party: string; senderName: string | null; text: string; isBoilerplate: boolean }

const NO_QUEUE = '(no queue)' // Same value as Filter.NoQueue in the API.
const LOCALE = undefined // The browser's own locale.

/** Inside Dynamics 365, drop whatever the user's security roles don't let them open. */
async function onlyReadableResults(response: SearchResponse): Promise<SearchResponse> {
  if (!insideDynamics || response.results.length === 0) return response
  const readable = await readableConversationIds(response.results.map(result => result.id))
  const results = response.results.filter(result => readable.has(result.id))
  return { ...response, results, hidden: response.results.length - results.length }
}

const recordLink = (result: Result) =>
  result.d365Url ?? (insideDynamics ? `${location.origin}/main.aspx?pagetype=entityrecord&etn=msdyn_ocliveworkitem&id=${result.id}` : null)

const formatDateTime = (iso: string) => new Date(iso).toLocaleString(LOCALE, { dateStyle: 'medium', timeStyle: 'short' })
const formatTime = (iso: string) => new Date(iso).toLocaleTimeString(LOCALE, { hour: '2-digit', minute: '2-digit' })
const formatMonth = (monthKey: string) =>
  new Date(`${monthKey}-01T12:00:00`).toLocaleDateString(LOCALE, { month: 'short', year: 'numeric' })

export default function App() {
  const [stats, setStats] = useState<Stats | null>(null)
  const [query, setQuery] = useState('')
  const [from, setFrom] = useState('')
  const [to, setTo] = useState('')
  const [channel, setChannel] = useState('')
  const [queue, setQueue] = useState('')
  const [mode, setMode] = useState<Mode>('verified')
  const [response, setResponse] = useState<SearchResponse | null>(null)
  const [status, setStatus] = useState<string | null>(null)
  const [error, setError] = useState<string | null>(null)
  const [needLogin, setNeedLogin] = useState(false)
  const runningSearch = useRef<AbortController | null>(null)

  const showError = useCallback((caught: unknown) => {
    if (caught instanceof LoginRequired) setNeedLogin(true)
    else setError((caught as Error).message)
  }, [])

  // On load: settings (inside Dynamics 365) and the figures for the filters. New conversations reach the
  // index from Blob Storage through the API; the browser never writes to it.
  const start = useCallback(async () => {
    try {
      if (insideDynamics) await loadSettings()
      setStats(await api<Stats>('/api/stats'))
    } catch (caught) {
      showError(caught)
    }
  }, [showError])

  useEffect(() => { start() }, [start])

  async function signIn() {
    try {
      await login()
      setNeedLogin(false)
      setError(null)
      await start()
    } catch (caught) {
      showError(caught)
    }
  }

  async function search(event: FormEvent) {
    event.preventDefault()
    if (!query.trim()) return
    runningSearch.current?.abort()
    const controller = new AbortController()
    runningSearch.current = controller

    const searchWith = async (searchMode: Mode) => onlyReadableResults(await post<SearchResponse>('/api/search',
      { query, mode: searchMode, limit: settings.candidates, from: from || null, to: to || null, channel: channel || null, queue: queue || null },
      controller.signal))

    setError(null)
    setResponse(null)
    try {
      // In verified mode the quick results are shown first and replaced once verification finishes.
      if (mode === 'verified') {
        setStatus('Searching...')
        setResponse(await searchWith('quick'))
        setStatus('Checking each conversation with AI...')
      } else {
        setStatus(mode === 'exhaustive' ? 'Reading every conversation in the date range with AI...' : 'Searching...')
      }
      setResponse(await searchWith(mode))
      setStatus(null)
    } catch (caught) {
      if (controller.signal.aborted) return
      showError(caught)
      setStatus(null)
    }
  }

  if (needLogin) {
    return (
      <main>
        <h1>Conversation Radar</h1>
        <p>Sign in with your Microsoft account to search.</p>
        <button type="button" className="primary" onClick={signIn}>Sign in</button>
        {error && <p className="error" role="alert">{error}</p>}
      </main>
    )
  }

  const months = stats?.byMonth ?? []
  return (
    <main>
      <header>
        <h1>Conversation Radar</h1>
        <p className="muted">Search your contact center conversations</p>
        {stats && (
          <p className="muted">
            {stats.conversations.toLocaleString(LOCALE)} conversations
            {months.length > 0 && `, from ${formatMonth(months[0].key!)} to ${formatMonth(months[months.length - 1].key!)}`}
          </p>
        )}
      </header>

      <form onSubmit={search}>
        <input
          className="query"
          value={query}
          onChange={event => setQuery(event.target.value)}
          placeholder="Which conversations talk about...?"
          aria-label="What do you want to find?"
          autoFocus
        />
        <div className="filters">
          <label>From <input type="date" value={from} onChange={event => setFrom(event.target.value)} /></label>
          <label>To <input type="date" value={to} onChange={event => setTo(event.target.value)} /></label>
          <label>Channel
            <select value={channel} onChange={event => setChannel(event.target.value)}>
              <option value="">All</option>
              {stats?.byChannel.filter(channelCount => channelCount.key).map(channelCount => (
                <option key={channelCount.key} value={channelCount.key!}>{channelCount.key} ({channelCount.count})</option>
              ))}
            </select>
          </label>
          <label>Queue
            <select value={queue} onChange={event => setQueue(event.target.value)}>
              <option value="">All</option>
              {stats?.byQueue.map(queueCount => (
                <option key={queueCount.key ?? NO_QUEUE} value={queueCount.key ?? NO_QUEUE}>
                  {queueCount.key ?? 'No queue'} ({queueCount.count})
                </option>
              ))}
            </select>
          </label>
          <label>Mode
            <select value={mode} onChange={event => setMode(event.target.value as Mode)}>
              <option value="quick">Quick (no AI)</option>
              <option value="verified">Verified</option>
              <option value="exhaustive">Exhaustive (whole date range)</option>
            </select>
          </label>
          <button type="submit" disabled={!query.trim()}>Search</button>
        </div>
      </form>

      {error && <p className="error" role="alert">{error}</p>}
      {status && <p className="status" role="status">{status}</p>}
      {response && <Results response={response} isFinal={!status} />}
    </main>
  )
}

function Results({ response, isFinal }: { response: SearchResponse; isFinal: boolean }) {
  const { results, plan } = response
  const isVerified = response.mode !== 'quick'
  return (
    <section>
      <p className="summary">
        <strong>{results.length} conversations</strong>
        {isVerified && `, ${response.checked} checked, ${response.discarded} discarded`}
        {response.failed > 0 && `, ${response.failed} could not be checked`}
        {!!response.hidden && `, ${response.hidden} hidden because you don't have access in Dynamics 365`}
        {isFinal && `, ${(response.elapsedMs / 1000).toFixed(1)} s`}
        {!isVerified && !isFinal && ', not checked yet'}
      </p>
      {plan && (
        <details className="plan">
          <summary>How the search was done</summary>
          <p><strong>Rule:</strong> {plan.criteria}</p>
          <p><strong>Keywords:</strong> {plan.keywords.join(', ')}</p>
          {(plan.dateFrom || plan.dateTo) && <p><strong>Dates in the question:</strong> from {plan.dateFrom ?? 'the start'} to {plan.dateTo ?? 'today'}</p>}
        </details>
      )}
      {results.length === 0 && isFinal && <p className="muted">No conversation meets the rule.</p>}
      <ol className="results">
        {results.map(result => <ResultCard key={result.id} result={result} />)}
      </ol>
    </section>
  )
}

function ResultCard({ result }: { result: Result }) {
  const [messages, setMessages] = useState<Message[] | null>(null)
  const [isOpen, setIsOpen] = useState(false)
  const [error, setError] = useState<string | null>(null)

  async function toggleTranscript() {
    setIsOpen(!isOpen)
    if (messages || isOpen) return
    try {
      const conversation = await api<{ messages: Message[] }>(`/api/conversations/${result.id}`)
      setMessages(conversation.messages)
    } catch (caught) {
      setError((caught as Error).message)
    }
  }

  const evidenceSeqs = new Set(result.evidence.map(evidence => evidence.seq))
  const link = recordLink(result)
  return (
    <li className="card">
      <div className="meta">
        <span>{formatDateTime(result.startedAt)}</span>
        {result.channel && <span className="tag">{result.channel}</span>}
        <span className="tag">{result.queue ?? 'no queue'}</span>
        <span>{result.customerName ?? result.customerPhone ?? 'Unknown customer'}</span>
        <span className="muted">{result.hasAgent ? `with an agent (${result.agentNames ?? '?'})` : 'bot only'}</span>
        {result.confidence !== null && (
          <span className="confidence" title="How confident the verifier is">{Math.round(result.confidence * 100)}%</span>
        )}
      </div>
      {result.reason && <p className="reason">{result.reason}</p>}
      {result.evidence.map(evidence => <blockquote key={evidence.seq}>{evidence.quote}</blockquote>)}
      <div className="actions">
        <button type="button" className="link" onClick={toggleTranscript} aria-expanded={isOpen}>
          {isOpen ? 'Hide transcript' : 'Show transcript'}
        </button>
        {link && <a href={link} target="_blank" rel="noreferrer">Open in Dynamics 365</a>}
      </div>
      {isOpen && error && <p className="error">{error}</p>}
      {isOpen && messages && (
        <ol className="transcript">
          {messages.map(message => (
            <li key={message.seq} className={messageClassName(message, evidenceSeqs)}>
              <span className="who">{formatTime(message.createdAt)} {partyLabel(message)}</span>
              <span className="text">{message.text}</span>
            </li>
          ))}
        </ol>
      )}
    </li>
  )
}

function messageClassName(message: Message, evidenceSeqs: Set<number>) {
  return [message.party, message.isBoilerplate && 'boilerplate', evidenceSeqs.has(message.seq) && 'evidence']
    .filter(Boolean)
    .join(' ')
}

function partyLabel(message: Message) {
  switch (message.party) {
    case 'customer': return 'Customer'
    case 'agent': return message.senderName ? `Agent (${message.senderName})` : 'Agent'
    case 'bot': return 'Bot'
    default: return `Internal note${message.senderName ? ` (${message.senderName})` : ''}`
  }
}
