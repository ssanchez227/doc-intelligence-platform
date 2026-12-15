// Shapes of the content endpoints (src/api/DocIntel.Api/Content/Dtos.cs).

export type Pdf = { status: 'None' | 'Pending' | 'Done' | 'Failed'; error: string | null }

// M3: whether the version is in the search index, and why not (UC-28).
export type IndexState = { status: 'Pending' | 'Indexed' | 'Failed'; error: string | null }

export type Version = {
  id: string
  number: string
  status: 'Draft' | 'Published' | 'Archived'
  fileName: string
  contentType: string
  sizeBytes: number
  authorName: string
  createdAt: string
  comment: string | null
  sourceNumber: string | null
  pdf: Pdf
  index: IndexState
}

export type Checkout = { userName: string; takenAt: string; baseVersionNumber: string; isMine: boolean }

export type Category = { id: number; name: string }

export type DocumentDetail = {
  id: string
  title: string
  description: string | null
  category: Category
  ownerName: string
  createdAt: string
  isRetired: boolean
  retiredAt: string | null
  retiredByName: string | null
  publishedVersion: Version | null
  latestVersion: Version | null
  checkouts: Checkout[]
  myCheckout: Checkout | null
  canEdit: boolean
  canAdminister: boolean
  canPublish: boolean
  groups: string[]
  canChangePermissions: boolean
  myReading: ReadingCheckout | null
  canCheckOutForReading: boolean
}

// UC-15: who can read a document, the groups it can be shared with, and whether the caller may change them.
export type Permissions = { groups: string[]; assignable: string[]; canChange: boolean }

// UC-17 and UC-19.
export type ReadingCheckout = {
  id: string
  readerName: string
  versionNumber: string
  takenAt: string
  returnedAt: string | null
  feedback: string | null
  isMine: boolean
}

export const feedbackMaxLength = 2000

export type DocumentSummary = {
  id: string
  title: string
  category: string
  ownerName: string
  isRetired: boolean
  publishedNumber: string | null
  latestNumber: string | null
  latestStatus: Version['status'] | null
  updatedAt: string
  checkoutCount: number
  readingByMe: boolean
  latestIndexStatus: IndexState['status'] | null
}

// Accepted formats (FileRules.cs); the API checks again.
export const acceptedExtensions = ['.pdf', '.txt', '.md', '.csv', '.html', '.xml', '.json', '.odt', '.ods', '.odp', '.odg']
export const maxFileBytes = 25 * 1024 * 1024

// UC-28: the caller's own check-ins that could not be indexed (DocumentService.FailedUploadsAsync).
export type FailedUpload = {
  documentId: string
  title: string
  versionId: string
  versionNumber: string
  fileName: string
  reason: string
  failedAt: string | null
}

// UC-20 (Search/SearchService.cs). Snippets are text parts; match marks the words found.
export type SnippetPart = { text: string; match: boolean }

export type SearchResult = {
  documentId: string
  title: string
  category: string
  versionId: string
  versionNumber: string
  status: Version['status']
  snippet: SnippetPart[]
}

export type SearchResponse = { query: string; count: number; results: SearchResult[] }
