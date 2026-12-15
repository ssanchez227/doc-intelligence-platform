import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useState, type FormEvent } from 'react'
import { Link, useSearchParams } from 'react-router'
import { ApiError } from '../api'
import type { Category, DocumentSummary, FailedUpload, SearchResponse, SnippetPart } from '../content/types'
import { formatDate } from '../format'
import { json, useApi, type Api } from '../useApi'

// Wireframe: Library with search. Only documents the signed-in user may read are listed
// or found. The search lives in the address (?q=&category=&status=&version=), so a search
// can be reloaded or shared, and Back returns to it.
export default function LibraryPage(props: { canSeeDrafts: boolean }) {
  const api = useApi()
  const [params, setParams] = useSearchParams()
  const searching = ['q', 'category', 'status', 'version'].some((k) => params.get(k))

  return (
    <>
      <h1>Library</h1>
      <FailedUploadsNotice api={api} />
      <SearchForm key={params.toString()} api={api} params={params} canSeeDrafts={props.canSeeDrafts} onSearch={setParams} />
      {searching ? <SearchResults api={api} params={params} onClear={() => setParams({})} /> : <DocumentTable api={api} />}
    </>
  )
}

function SearchForm(props: {
  api: Api
  params: URLSearchParams
  canSeeDrafts: boolean
  onSearch: (params: Record<string, string>) => void
}) {
  const { api, params } = props
  const categories = useQuery({ queryKey: ['categories'], queryFn: () => json<Category[]>(api, '/api/categories') })
  const [q, setQ] = useState(params.get('q') ?? '')
  const [category, setCategory] = useState(params.get('category') ?? '')
  const [status, setStatus] = useState(params.get('status') ?? '')
  const [version, setVersion] = useState(params.get('version') ?? '')

  function submit(event: FormEvent) {
    event.preventDefault()
    const next: Record<string, string> = {}
    if (q.trim()) next.q = q.trim()
    if (category) next.category = category
    if (status) next.status = status
    if (version.trim()) next.version = version.trim()
    props.onSearch(next)
  }

  return (
    <form role="search" className="card search" onSubmit={submit}>
      <label className="grow">
        Search
        <input type="search" value={q} maxLength={200} placeholder="Words to find" onChange={(e) => setQ(e.target.value)} />
      </label>
      <label>
        Category
        <select value={category} onChange={(e) => setCategory(e.target.value)}>
          <option value="">Any</option>
          {categories.data?.map((c) => (
            <option key={c.id} value={c.id}>
              {c.name}
            </option>
          ))}
        </select>
      </label>
      <label>
        State
        <select value={status} onChange={(e) => setStatus(e.target.value)}>
          <option value="">{props.canSeeDrafts ? 'Published and drafts' : 'Published'}</option>
          <option value="Published">Published only</option>
          {props.canSeeDrafts && <option value="Draft">Drafts only</option>}
          <option value="Archived">Archived</option>
        </select>
      </label>
      <label>
        Version
        <input
          className="narrow"
          value={version}
          placeholder="e.g. 1.0"
          pattern="\d{1,4}\.\d{1,4}"
          title="A version number such as 1.0 or 0.2"
          onChange={(e) => setVersion(e.target.value)}
        />
      </label>
      <button type="submit" className="btn primary">
        Search
      </button>
    </form>
  )
}

function SearchResults(props: { api: Api; params: URLSearchParams; onClear: () => void }) {
  const { api, params } = props
  const query = new URLSearchParams()
  for (const key of ['q', 'category', 'status', 'version']) {
    const value = params.get(key)
    if (value) query.set(key, value)
  }
  const path = `/api/search?${query.toString()}`
  const search = useQuery({ queryKey: ['search', path], queryFn: () => json<SearchResponse>(api, path), retry: false })

  const clear = (
    <button type="button" className="link" onClick={props.onClear}>
      Clear search
    </button>
  )
  if (search.isPending) return <p>Searching…</p>
  if (search.isError) {
    const unavailable = search.error instanceof ApiError && search.error.status === 503
    return (
      <p role="alert">
        {unavailable ? 'Search is not available right now.' : `The search failed: ${search.error.message}`} {clear}
      </p>
    )
  }

  const { count, results } = search.data
  return (
    <section aria-label="Search results">
      <div className="toolbar">
        <span>
          {count === 0 ? 'No documents found.' : count === 1 ? '1 document found.' : `${count} documents found.`}
        </span>
        <span className="muted">Only documents you are allowed to read are searched.</span>
        {clear}
      </div>
      <ol className="results">
        {results.map((r) => (
          <li key={r.documentId} className="card result">
            <div>
              <Link to={`/documents/${r.documentId}`}>{r.title}</Link> <span className="chip">{r.category}</span>{' '}
              <span className="muted">
                Version {r.versionNumber}, {r.status.toLowerCase()}
              </span>
            </div>
            <Snippet parts={r.snippet} />
          </li>
        ))}
      </ol>
    </section>
  )
}

// Text parts only: React escapes them, so nothing in a document is rendered as markup.
function Snippet(props: { parts: SnippetPart[] }) {
  return (
    <p className="snippet">
      {props.parts.map((p, i) => (p.match ? <mark key={i}>{p.text}</mark> : <span key={i}>{p.text}</span>))}
    </p>
  )
}

// UC-28: the user's own check-ins that could not be indexed, until retried or replaced.
function FailedUploadsNotice(props: { api: Api }) {
  const { api } = props
  const queryClient = useQueryClient()
  const failed = useQuery({
    queryKey: ['failed-uploads'],
    queryFn: () => json<FailedUpload[]>(api, '/api/documents/failed-uploads'),
  })
  const retry = useMutation({
    mutationFn: (f: FailedUpload) =>
      api(`/api/documents/${f.documentId}/versions/${f.versionId}/retry-indexing`, { method: 'POST' }),
    onSettled: (_data, _error, f) => {
      void queryClient.invalidateQueries({ queryKey: ['failed-uploads'] })
      void queryClient.invalidateQueries({ queryKey: ['documents'] })
      void queryClient.invalidateQueries({ queryKey: ['history', f.documentId] })
    },
  })

  if (!failed.data?.length) return null
  return (
    <section className="notice failed" role="status" aria-label="Uploads that could not be indexed">
      <strong>
        {failed.data.length === 1 ? 'One of your uploads' : `${failed.data.length} of your uploads`} could not be made
        searchable.
      </strong>{' '}
      Retry, or check in a new file to replace it.
      <ul>
        {failed.data.map((f) => (
          <li key={f.versionId}>
            <Link to={`/documents/${f.documentId}`}>{f.title}</Link> {f.versionNumber} ({f.fileName}): {f.reason}{' '}
            <button type="button" className="link" disabled={retry.isPending} onClick={() => retry.mutate(f)}>
              Retry
            </button>
          </li>
        ))}
      </ul>
      {retry.isError && <p className="error-text">{retry.error.message}</p>}
    </section>
  )
}

function DocumentTable(props: { api: Api }) {
  const { api } = props
  const [retired, setRetired] = useState(false)
  const documents = useQuery({
    queryKey: ['documents', { retired }],
    queryFn: () => json<DocumentSummary[]>(api, `/api/documents?retired=${retired}`),
  })

  return (
    <>
      <div className="toolbar">
        <label className="check">
          <input type="checkbox" checked={retired} onChange={(e) => setRetired(e.target.checked)} />
          Show retired documents
        </label>
        <span className="muted">Only documents you are allowed to read are listed.</span>
      </div>
      {documents.isPending ? (
        <p>Loading documents…</p>
      ) : documents.isError ? (
        <p role="alert">The documents could not be loaded: {documents.error.message}</p>
      ) : documents.data.length === 0 ? (
        <p className="muted">{retired ? 'No retired documents.' : 'No documents yet.'}</p>
      ) : (
        <div className="card table-wrap">
          <table>
            <thead>
              <tr>
                <th>Title</th>
                <th>Category</th>
                <th>Version</th>
                <th>State</th>
                <th>Updated</th>
                <th>Checked out</th>
              </tr>
            </thead>
            <tbody>
              {documents.data.map((d) => (
                <tr key={d.id}>
                  <td>
                    <Link to={`/documents/${d.id}`}>{d.title}</Link>
                    {d.readingByMe && (
                      <>
                        {' '}
                        <span className="chip" title="You have this checked out for reading">
                          Reading
                        </span>
                      </>
                    )}
                  </td>
                  <td>{d.category}</td>
                  <td>
                    {d.publishedNumber ?? '—'}
                    {d.latestNumber !== d.publishedNumber && <span className="muted"> (latest {d.latestNumber})</span>}
                  </td>
                  <td>
                    <span className="chip">{d.isRetired ? 'Retired' : d.latestStatus}</span>
                    {!d.isRetired && d.latestIndexStatus === 'Failed' && (
                      <>
                        {' '}
                        <span className="chip warn" title="The latest version could not be indexed for search">
                          Not searchable
                        </span>
                      </>
                    )}
                    {!d.isRetired && d.latestIndexStatus === 'Pending' && <span className="hint"> Indexing</span>}
                  </td>
                  <td>{formatDate(d.updatedAt)}</td>
                  <td className={d.checkoutCount ? undefined : 'muted'}>
                    {d.checkoutCount ? `${d.checkoutCount} editing` : 'No'}
                  </td>
                </tr>
              ))}
            </tbody>
          </table>
        </div>
      )}
    </>
  )
}
