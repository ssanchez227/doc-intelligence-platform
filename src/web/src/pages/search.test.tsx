import { fireEvent, screen, waitFor, within } from '@testing-library/react'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { DocumentDetail, DocumentSummary, FailedUpload, SearchResponse, Version } from '../content/types'
import { fakeApi, json, me, renderApp, route, signIn } from '../testing'

const categories = route('GET', '/api/categories', () =>
  json([
    { id: 1, name: 'General' },
    { id: 3, name: 'Finance' },
  ]),
)
const noFailures = route('GET', '/api/documents/failed-uploads', () => json([]))
const noDocuments = route('GET', '/api/documents?retired=false', () => json([]))

const found: SearchResponse = {
  query: 'budget',
  count: 1,
  results: [
    {
      documentId: 'doc-1',
      title: 'Budget 2027',
      category: 'Finance',
      versionId: 'v-1',
      versionNumber: '1.0',
      status: 'Published',
      snippet: [
        { text: 'The ', match: false },
        { text: 'budget', match: true },
        { text: ' grows <script>alert(1)</script> in Q3.', match: false },
      ],
    },
  ],
}

beforeEach(() => {
  vi.clearAllMocks()
  signIn()
})
afterEach(() => vi.unstubAllGlobals())

describe('Library search (UC-20)', () => {
  it('searches with the words and filters, and shows the results with the match marked', async () => {
    const { calls } = fakeApi(me(['readers']), categories, noFailures, noDocuments, route('GET', /^\/api\/search\?/, () => json(found)))
    renderApp('/')

    fireEvent.change(await screen.findByLabelText('Search'), { target: { value: ' budget ' } })
    await screen.findByRole('option', { name: 'Finance' })
    fireEvent.change(screen.getByLabelText('Category'), { target: { value: '3' } })
    fireEvent.change(screen.getByLabelText('State'), { target: { value: 'Archived' } })
    fireEvent.change(screen.getByLabelText('Version'), { target: { value: '1.0' } })
    fireEvent.click(screen.getByRole('button', { name: 'Search' }))

    const link = await screen.findByRole('link', { name: 'Budget 2027' })
    expect(link).toHaveAttribute('href', '/documents/doc-1')
    expect(screen.getByText('1 document found.')).toBeInTheDocument()
    const result = link.closest('li')!
    expect(within(result).getByText('budget').tagName).toBe('MARK')
    expect(within(result).getByText('Version 1.0, published')).toBeInTheDocument()
    // Document text is shown as text, never run as markup.
    expect(result.querySelector('script')).toBeNull()
    expect(within(result).getByText(/<script>alert\(1\)<\/script>/)).toBeInTheDocument()
    expect(calls.some((c) => c.path === '/api/search?q=budget&category=3&status=Archived&version=1.0')).toBe(true)
  })

  it('offers readers no drafts filter, and contributors one', async () => {
    fakeApi(me(['readers']), categories, noFailures, noDocuments)
    const { unmount } = renderApp('/')
    const state = await screen.findByLabelText('State')
    expect(within(state).queryByRole('option', { name: 'Drafts only' })).toBeNull()
    expect(within(state).getByRole('option', { name: 'Published' })).toBeInTheDocument()
    unmount()

    fakeApi(me(['contributors']), categories, noFailures, noDocuments)
    renderApp('/')
    const contributorState = await screen.findByLabelText('State')
    expect(within(contributorState).getByRole('option', { name: 'Drafts only' })).toBeInTheDocument()
  })

  it('says when nothing was found, and clearing the search brings back the library', async () => {
    fakeApi(
      me(['readers']),
      categories,
      noFailures,
      route('GET', '/api/documents?retired=false', () => json([])),
      route('GET', /^\/api\/search\?/, () => json({ query: 'zebra', count: 0, results: [] })),
    )
    renderApp('/?q=zebra')

    await screen.findByText('No documents found.')
    expect(screen.getByLabelText('Search')).toHaveValue('zebra')
    fireEvent.click(screen.getByRole('button', { name: 'Clear search' }))

    await screen.findByText('No documents yet.')
    expect(screen.getByLabelText('Search')).toHaveValue('')
  })

  it('says so when search is not available', async () => {
    fakeApi(me(), categories, noFailures, route('GET', /^\/api\/search\?/, () => json({ error: 'Search is not configured.' }, 503)))
    renderApp('/?q=anything')

    expect(await screen.findByRole('alert')).toHaveTextContent('Search is not available right now.')
  })

  it('shows the API refusal of a bad filter', async () => {
    fakeApi(me(), categories, noFailures, route('GET', /^\/api\/search\?/, () => json({ error: 'Version must look like 1.0 or 0.2.' }, 400)))
    renderApp('/?version=9.9.9')

    expect(await screen.findByRole('alert')).toHaveTextContent('Version must look like 1.0 or 0.2.')
  })
})

const failure: FailedUpload = {
  documentId: 'doc-2',
  title: 'Scanned invoice',
  versionId: 'v-2',
  versionNumber: '0.1',
  fileName: 'invoice.pdf',
  reason: 'The file contains no text to index (it may be a scanned image).',
  failedAt: '2026-12-14T10:00:00Z',
}

describe('Indexing failures (UC-28)', () => {
  it('tells the author which uploads could not be made searchable and retries one', async () => {
    let failures = [failure]
    const { calls } = fakeApi(
      me(),
      categories,
      noDocuments,
      route('GET', '/api/documents/failed-uploads', () => json(failures)),
      route('POST', '/api/documents/doc-2/versions/v-2/retry-indexing', () => {
        failures = []
        return json({})
      }),
    )
    renderApp('/')

    const notice = await screen.findByRole('status', { name: 'Uploads that could not be indexed' })
    expect(within(notice).getByText(/One of your uploads could not be made searchable/)).toBeInTheDocument()
    expect(within(notice).getByText(/it may be a scanned image/)).toBeInTheDocument()
    expect(within(notice).getByRole('link', { name: 'Scanned invoice' })).toHaveAttribute('href', '/documents/doc-2')

    fireEvent.click(within(notice).getByRole('button', { name: 'Retry' }))

    await waitFor(() => expect(screen.queryByRole('status', { name: 'Uploads that could not be indexed' })).toBeNull())
    expect(calls.some((c) => c.method === 'POST' && c.path === '/api/documents/doc-2/versions/v-2/retry-indexing')).toBe(true)
  })

  it('marks a document whose latest version is not searchable in the library', async () => {
    const summary: DocumentSummary = {
      id: 'doc-2',
      title: 'Scanned invoice',
      category: 'Finance',
      ownerName: 'Test Contributor',
      isRetired: false,
      publishedNumber: null,
      latestNumber: '0.1',
      latestStatus: 'Draft',
      updatedAt: '2026-12-14T10:00:00Z',
      checkoutCount: 0,
      readingByMe: false,
      latestIndexStatus: 'Failed',
    }
    fakeApi(me(), categories, noFailures, route('GET', '/api/documents?retired=false', () => json([summary])))
    renderApp('/')

    const row = (await screen.findByRole('link', { name: 'Scanned invoice' })).closest('tr')!
    expect(within(row).getByText('Not searchable')).toBeInTheDocument()
  })

  it('shows the reason against the version and lets a contributor retry it', async () => {
    const failed: Version = {
      id: 'v-2',
      number: '0.1',
      status: 'Draft',
      fileName: 'invoice.pdf',
      contentType: 'application/pdf',
      sizeBytes: 1000,
      authorName: 'Test Contributor',
      createdAt: '2026-12-14T10:00:00Z',
      comment: null,
      sourceNumber: null,
      pdf: { status: 'None', error: null },
      index: { status: 'Failed', error: 'The file could not be read as a PDF.' },
    }
    const doc = {
      id: 'doc-2',
      title: 'Scanned invoice',
      description: null,
      category: { id: 3, name: 'Finance' },
      ownerName: 'Test Contributor',
      createdAt: '2026-12-14T10:00:00Z',
      isRetired: false,
      retiredAt: null,
      retiredByName: null,
      publishedVersion: null,
      latestVersion: failed,
      checkouts: [],
      myCheckout: null,
      canEdit: true,
      canAdminister: false,
      canPublish: false,
      groups: ['finance'],
      canChangePermissions: true,
      myReading: null,
      canCheckOutForReading: false,
    } satisfies DocumentDetail
    let history = [failed]
    const { calls } = fakeApi(
      me(),
      route('GET', '/api/documents/doc-2', () => json(doc)),
      route('GET', '/api/documents/doc-2/versions', () => json(history)),
      route('GET', '/api/documents/doc-2/reading', () => json([])),
      route('POST', '/api/documents/doc-2/versions/v-2/retry-indexing', () => {
        history = [{ ...failed, index: { status: 'Pending', error: null } }]
        return json(history[0])
      }),
    )
    renderApp('/documents/doc-2')

    expect(await screen.findByText('Not searchable: The file could not be read as a PDF.')).toBeInTheDocument()
    fireEvent.click(screen.getByRole('button', { name: 'Retry' }))

    await screen.findByText('Version 0.1 will be indexed again.')
    await screen.findByText('Being made searchable')
    expect(calls.some((c) => c.method === 'POST' && c.path === '/api/documents/doc-2/versions/v-2/retry-indexing')).toBe(true)
  })
})
