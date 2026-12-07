variable "project" {
  description = "Short project code used in resource names."
  type        = string
  default     = "dip"
}

variable "environment" {
  description = "Environment name, such as dev or demo."
  type        = string

  validation {
    condition     = contains(["dev", "demo"], var.environment)
    error_message = "environment must be dev or demo."
  }
}

variable "location" {
  description = "Azure region."
  type        = string
  default     = "centralus"
}

variable "sql_admin_group" {
  description = "Entra principal that administers the SQL server (SQL uses Entra-only authentication)."
  type = object({
    login     = string
    object_id = string
  })
}

variable "log_daily_cap_gb" {
  description = "Daily ingestion cap for Log Analytics. 0.15 GB a day keeps a month under the 5 GB free allowance."
  type        = number
  default     = 0.15
}

variable "budget_amount" {
  description = "Monthly budget for the environment's resource group, in the billing currency."
  type        = number
  default     = 10
}

variable "budget_start_date" {
  description = "First day of the budget period, as YYYY-MM-01T00:00:00Z. Must be the current or a later month when first created."
  type        = string
}

variable "budget_contact_emails" {
  description = "Who receives budget alerts. Pass in a gitignored tfvars file or TF_VAR_budget_contact_emails; never commit it."
  type        = list(string)
  sensitive   = true
}

variable "placeholder_image" {
  description = "Image the container apps start with, until CI deploys the real ones."
  type        = string
  default     = "mcr.microsoft.com/k8se/quickstart:latest"
}

variable "github_repository" {
  description = "Repository part of the GitHub OIDC subject claim, in the immutable form owner@owner_id/name@repo_id (from the repo's actions/oidc/customization/sub API)."
  type        = string
}

variable "entra_tenant_id" {
  description = "Tenant that issues the API's access tokens (infra/identity output tenant_id)."
  type        = string
}

variable "api_audience" {
  description = "The API's client ID, which v2 access tokens carry as aud (infra/identity output api_client_id)."
  type        = string
}

variable "group_object_ids" {
  description = "Entra group object IDs by group key (readers, contributors, reviewers, administrators, finance, hr): infra/identity output group_object_ids. The API maps token groups to keys with them."
  type        = map(string)
  default     = {}
}

variable "dev_publish" {
  description = "Turns on the Administrators-only publish endpoint that stands in for the review until M5."
  type        = bool
  default     = false
}

variable "search_sku" {
  description = "AI Search tier: free while it passes the M3 capacity and sign-in tests, otherwise basic (about $74 a month, created only for sessions). See the decision log, M3."
  type        = string
  default     = "free"

  validation {
    condition     = contains(["free", "basic"], var.search_sku)
    error_message = "search_sku must be free or basic."
  }
}

variable "search_index_name" {
  description = "Name of the chunk index the worker creates and the API queries."
  type        = string
  default     = "chunks"
}

variable "embedding_capacity" {
  description = "Embedding deployment rate limit, in thousands of tokens per minute. Billing is per token, so this caps throughput, not cost."
  type        = number
  default     = 50
}
