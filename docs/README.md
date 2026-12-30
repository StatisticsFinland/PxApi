# PxApi

PxApi is a .NET 10.0 Web API for accessing PX statistical datasets. It provides table listings, table metadata and data retrieval with flexible dimension filtering and caching across multiple storage backends (local file system, Azure File Share, Azure Blob Storage).

## Implemented Features

- Table listing with paging (`/meta/databases/{database}/tables`)
- Table metadata in JSON-stat 2.0 (`/meta/databases/{database}/tables/{table}`)
- Data retrieval with filter semantics (code, range, positional) via GET query parameters or POST body (`/data/databases/{database}/tables/{table}`)
- Content negotiation (JSON-stat 2.0 or CSV) using the `Accept` header
- Cache management endpoints for entire databases, table lists, and individual tables
- Global and per-database caching (file lists, metadata, data, source versions)
- Feature flags (cache and search endpoint visibility, and search OpenAPI documentation visibility)
- Controller-specific API key authentication for supported controllers
- Multiple storage types: Mounted (local / network), Azure File Share, Azure Blob Storage, Azure Binary Blob Storage
- Query size limits returning HTTP 413 when exceeded
- Metadata search across tables, dimensions, and values (`/meta/search`, `/meta/databases/{database}/search`)
- Health check endpoint for database and search backend readiness (`/health`)
- Info endpoint for application name and version (`/info`)
- Swagger / OpenAPI documentation with custom schema & document filters
- HEAD and OPTIONS support for discoverability and CORS pre-flight

## Endpoints

### Info
`GET /info`
Returns basic application information including the application name and current version. This endpoint is hidden from OpenAPI documentation.

Responses:
- `200 OK` JSON object containing application information

### Health
`GET /health`
Returns overall application health, including configured database connections and the search backend when the Search feature is enabled. This endpoint is hidden from OpenAPI documentation.

Responses:
- `200 OK` all configured dependencies are healthy
- `401 Unauthorized` missing / invalid API key (when `Authentication:Health` is configured)
- `503 Service Unavailable` one or more configured dependencies are unhealthy

### Databases
`GET /meta/databases?lang=fi`
Returns a list of available databases with their metadata.

Query parameters:
- `lang` (optional, default `fi`): Language used for name and description resolution.

Responses:
- `200 OK` JSON array containing database listing items
- `400 Bad Request` requested language not supported
- `401 Unauthorized` missing / invalid API key (when authentication configured)

Additional methods:
- `HEAD /meta/databases` validates existence of the database collection resource
- `OPTIONS /meta/databases` returns Allow header (`GET,HEAD,OPTIONS`)

### Tables
`GET /meta/databases/{database}/tables?lang=fi&page=1&pageSize=50`
Returns a paged list of tables ordered by PX file name.

Query parameters:
- `lang` (optional, default `fi`): Language used for metadata resolution.
- `page` (optional, >=1, default `1`)
- `pageSize` (optional, 1-100, default `50`)

Responses:
- `200 OK` JSON body containing table listing and paging info
- `400 Bad Request` invalid paging values or unsupported language
- `401 Unauthorized` missing / invalid API key (when authentication configured)
- `404 Not Found` database missing

Additional methods:
- `HEAD /meta/databases/{database}/tables` validates existence and paging values
- `OPTIONS /meta/databases/{database}/tables` returns Allow header (`GET,HEAD,OPTIONS`)

### Metadata
`GET /meta/databases/{database}/tables/{table}?lang=fi`
Returns JSON-stat 2.0 metadata (structure only, no data filtering).

Query parameters:
- `lang` (optional): If omitted uses table default language

Responses:
- `200 OK` JSON-stat 2.0 metadata
- `400 Bad Request` language not available
- `401 Unauthorized` missing / invalid API key (when authentication configured)
- `404 Not Found` database or table missing
- `500 Internal Server Error` unexpected error

Additional methods:
- `HEAD /meta/databases/{database}/tables/{table}` existence & language validation only
- `OPTIONS /meta/databases/{database}/tables/{table}` returns Allow header (`GET,HEAD,OPTIONS`)

### Data
`GET /data/databases/{database}/tables/{table}?filters=TIME:from=2020&filters=TIME:to=2024&filters=REGION:code=001,002`

Retrieves data values applying filters to dimensions. Content negotiation support for json and csv:

- `Accept: application/json` or `*/*` -> JSON-stat 2.0
- `Accept: text/csv` -> CSV format with containing table description, selected value names and data.

####CSV Export Structure:####
- Table description as A1 cell header
- Stub dimensions (rows) and heading dimensions (columns) based on PX file metadata
- Automatic filtering of single-value elimination/total dimensions for cleaner output
- Formatting of missing values using PX-standard dot codes (`.`, `..`, `...`, etc.)
- Culture-invariant number formatting with period as decimal separator

Filter syntax (GET query parameters):
Each filter supplied via repeated `filters` query parameter: `dimensionCode:filterType=value`
Supported `filterType` values:
- `code` one or many codes (comma-separated), supports `*` wildcard
- `from` lower bound for range (supports wildcard `*` inside value)
- `to` upper bound for range (supports wildcard `*` inside value)
- `first` selects first N positions (positive integer)
- `last` selects last N positions (positive integer)

Rules:
- One filter per dimension.
- Wildcard `*` matches zero or more characters in code/from/to values.

POST alternative:
`POST /data/databases/{database}/tables/{table}` with JSON body mapping dimension codes to filter objects.
Example body:
```json
{
  "TIME": { "type": "from", "query": ["2020"] },
  "REGION": { "type": "code", "query": ["001", "002"] }
}
```

Query parameters (POST):
- `lang` optional language (defaults to table default)

Responses (GET & POST):
- `200 OK` JSON-stat 2.0 object or CSV text
- `400 Bad Request` invalid filters / language not available
- `401 Unauthorized` missing / invalid API key (when authentication configured)
- `404 Not Found` database or table missing
- `406 Not Acceptable` unsupported `Accept` header value
- `413 Payload Too Large` request cell count exceeds configured limit
- `415 Unsupported Media Type` (POST invalid content type)

Additional methods:
- `HEAD /data/databases/{database}/tables/{table}?lang=fi` existence & language validation only
- `OPTIONS /data/databases/{database}/tables/{table}` returns Allow header (`GET,POST,HEAD,OPTIONS`)

### Search
`GET /meta/search?q=population&scope=content&lang=fi&page=1&pageSize=20`
Searches across all databases for tables, dimensions, and values.

Requires feature flag `SearchController = true` in `FeatureManagement`. When disabled, all search endpoints return 404 and are hidden from OpenAPI documentation.

Query parameters:
- `q` (required): Search query string (max 400 characters).
- `scope` (optional): `content`, `dimension`, `value`, `geo`, `all`, or `semantic`. When omitted, defaults to `content`. The first five scopes retain lexical behavior; `semantic` explicitly selects semantic kNN.
- `lang` (optional, default configured language): Language code (ISO 639-1).
- `page` (optional, >=1, default `1`): Page number.
- `pageSize` (optional, 1-100, default `20`): Items per page.

Semantic searches retrieve a configured bounded ranking, validate and deduplicate
table identities, skip missing tables, then paginate and enrich only the requested
page. Broken metadata on that page returns `500`. A page starting
beyond the configured boundary returns `400`. `totalItems` counts the validated
bounded set, not all relevant documents. Independent requests can return different
counts or rankings. The semantic embedding omits classification and geographic
values; use the corresponding lexical scopes for those searches. A semantic
request returns `503` when semantic search is disabled or the backend is unavailable.
Semantic search uses the same language index as lexical search; its index must
contain compatible semantic fields for the requested data.
OpenAPI describes semantic search only when it is enabled in the current configuration.

The existing lexical query searches text fields, not Elasticsearch `_id`;
exact or partial table-ID discovery is not guaranteed by the current index
mapping. `scope=semantic` does not provide an identifier lookup fallback.

Responses:
- `200 OK` JSON object with search results and paging info
- `400 Bad Request` missing query, invalid paging, or unsupported language
- `401 Unauthorized` missing / invalid API key (when `Authentication:Search` is configured)
- `503 Service Unavailable` search backend unavailable

Database-scoped search:
`GET /meta/databases/{database}/search?q=population&lang=fi`
Searches within a single database.

Additional responses:
- `404 Not Found` database not found

Additional methods:
- `HEAD /meta/search` validates the global search endpoint exists
- `HEAD /meta/databases/{database}/search` validates the database-scoped search endpoint (returns 404 if database not found)
- `OPTIONS /meta/search` returns Allow header (`GET,HEAD,OPTIONS`)
- `OPTIONS /meta/databases/{database}/search` returns Allow header (`GET,HEAD,OPTIONS`)

### Cache
Requires feature flag `CacheController = true` and valid API key when authentication is enabled. Cache endpoints are always hidden from OpenAPI documentation.

- `DELETE /cache/databases/{database}` clears all cache entries (file list, metadata, data, source version) for a database.
- `DELETE /cache/databases/{database}/tables` clears only the cached table list. The next lookup rebuilds it, discovering newly added tables without clearing existing tables' metadata, data, or source-version caches.
- `DELETE /cache/databases/{database}/tables/{id}` clears all cache entries for a single table.

Cache invalidation affects only the current API instance.

Responses:
- `200 OK` success message
- `401 Unauthorized` missing / invalid API key (when authentication configured)
- `404 Not Found` database or table not found
- `500 Internal Server Error` unexpected error

## Filter Model (POST)
Filter object structure:
```json
{
  "<DIMENSION_CODE>": {
    "type": "code | from | to | first | last",
    "query": ["value1", "value2"]
  }
}
```
Notes:
- `first` / `last` use a single positive integer value in `query`.
- `from` / `to` use one value each.
- `code` can contain multiple codes.

## Configuration
Provided via `appsettings.json`.

Key sections:
- `RootUrl` Base absolute URL used for generated links & OpenAPI servers.
- `ApplicationInsights` Application Insights connection configuration:
  - `ConnectionString` Application Insights connection string (can be overridden by `APPLICATIONINSIGHTS_CONNECTION_STRING` environment variable)
- `Logging` Standard .NET logging configuration for Application Insights log level filtering:
  - `ApplicationInsights:LogLevel:Default` Minimum log level to send to Application Insights (Debug, Information, Warning, Error, Critical). Defaults to Information.
- `DataBases` Array of database definitions:
  - `Type` One of `Mounted`, `FileShare`, `BlobStorage`, `BinaryBlobStorage`
  - `Id` Unique id
  - `CacheConfig` Per-database cache sizing overrides
  - `Custom` Backend-specific connection settings:
    - `Mounted`: `RootPath` — absolute path to the local or network directory containing PX files
    - `FileShare`: `StoragePath` — Azure File Share service URL, `ShareName` — name of the file share
    - `BlobStorage`: `StoragePath` — Azure Blob Storage service URL, `ContainerName` — name of the blob container
    - `BinaryBlobStorage`: `StoragePath` — Azure Blob Storage service URL, `ContainerName` — name of the blob container
- `Cache` Global memory cache sizing (applies to `MemoryCache`):
  - `MaxSizeBytes` (default 524288000)
  - `DefaultDataCellSize`
  - `DefaultUpdateTaskSize`
  - `DefaultFileListSize`
  - `DefaultMetaSize`
  - `DefaultAliasSize`
- `QueryLimits` Request size limits:
  - `JsonMaxCells` (used for any future JSON minimal format endpoints)
  - `JsonStatMaxCells` (enforced in current data endpoints; exceeding returns 413)
- `FeatureManagement` Feature flags:
  - `CacheController` Enables cache management endpoints (default `false`). Cache endpoints remain hidden from OpenAPI documentation.
  - `SearchController` Enables search endpoints and their OpenAPI documentation (default `false`)
- `Authentication` Controller-specific API key settings — see [Authentication](Authentication.md)
- `Search` Elasticsearch search backend configuration:
  - Configure exactly one of `CloudId` (Elastic Cloud deployment identifier) or `EndpointUrl` (absolute HTTP(S) endpoint, including Elastic Cloud Serverless)
  - `IndexPrefix` Index name prefix (language code is appended as suffix, e.g. `my-index-fi`)
  - The API key is sourced from the `SEARCH_API_KEY` environment variable (not from appsettings)
- `OpenApi` Metadata (contact, license) for Swagger document
- `LogOptions` NLog file logging configuration:
  - `Folder` Directory for log files (empty disables file logging)
  - `SysId` System identifier for log entries
  - `Level` Minimum log level for file logging (Debug, Information, Warning, Error, Critical)
  - `AuditLog` Audit logging settings

### Application Insights Configuration

Application Insights integration is optional and automatically enabled when a connection string is provided. Log level filtering uses the standard .NET `Logging` configuration section, keeping it separate from file logging controlled by `LogOptions` and NLog.

```json
{
  "ApplicationInsights": {
    "ConnectionString": "InstrumentationKey=your-key;IngestionEndpoint=https://..."
  },
  "Logging": {
    "ApplicationInsights": {
      "LogLevel": {
        "Default": "Information"
      }
    }
  }
}
```

**Connection String Sources (in order of priority):**
1. `APPLICATIONINSIGHTS_CONNECTION_STRING` environment variable
2. `ApplicationInsights:ConnectionString` in appsettings.json

**Settings:**
- **ApplicationInsights:ConnectionString**: Application Insights connection string. If empty or missing, Application Insights is disabled.
- **Logging:ApplicationInsights:LogLevel:Default**: Minimum log level to send to Application Insights (Debug, Information, Warning, Error, Critical). Defaults to Information. You can also set per-category log levels (e.g., `"Microsoft": "Warning"`).

**Environment Variable Configuration:**
```bash
# Enable Application Insights via environment variable
APPLICATIONINSIGHTS_CONNECTION_STRING="InstrumentationKey=your-key;IngestionEndpoint=https://..."

# Override log level via environment variable
Logging__ApplicationInsights__LogLevel__Default=Debug
```

**Logging Architecture:**
- **File Logs**: Controlled by NLog configuration and `LogOptions` section
- **Application Insights**: Connection controlled by `ApplicationInsights` section, log level controlled by `Logging:ApplicationInsights:LogLevel` section
- Both systems operate independently - you can have file logging without Application Insights, Application Insights without file logging, or both together

## Authentication

PxApi supports optional controller-specific API key authentication. Dedicated configuration is available for Cache, Databases, Tables, Metadata, Data, Search, and Health controllers. When no key is configured for a controller, its endpoints remain publicly accessible.

The hidden `InfoController` endpoint does not currently have a dedicated authentication section and therefore remains public.

See [Authentication](Authentication.md) for full configuration details, environment variable setup, and security notes.

## Environment Variables

Key environment variables used by the application:

| Variable | Description |
|---|---|
| `SEARCH_API_KEY` | API key for authenticating with the Elasticsearch cluster (required for search) |
| `APPLICATIONINSIGHTS_CONNECTION_STRING` | Application Insights connection string (optional, overrides appsettings value) |

## Caching
Global cache size limit controlled via `Cache.MaxSizeBytes`. Individual item sizes use defaults above or per-database overrides. Cached entities:
- File lists
- Metadata objects
- Data arrays
- Source versions (per PX file)

## Storage Backends
- Mounted (local / network path) direct file access
- Azure File Share via Azure Storage SDK
- Azure Blob Storage via Azure Storage SDK
- Azure Binary Blob Storage via Azure Storage SDK (binary-optimized blob access)

### Binary Blob Storage Layout

`BinaryBlobStorage` expects these paths inside the configured container:
- Metadata: `meta/{database}/{table}_{timestamp}.meta.json`
- Binary data: `bin/{database}/{table}/{contentValueCode}_{timestamp}.pxb`

## Content Negotiation
Specify desired format with `Accept` header:
- `application/json` -> JSON-stat 2.0
- `text/csv` -> Table description, selected value names and data in CSV format
- `*/*` or empty -> JSON-stat 2.0

## Error Handling
Central exception handling returns standardized 500 responses and 400 responses for invalid requests. Specific endpoints return 400/404/406/413/415 as described.

## Development
1. Configure `appsettings.json` with databases, cache settings, and optionally authentication.
2. Run the application.
3. Access Swagger UI at root (`/`) for interactive documentation (`openapi/document.json`).

## Running with the sample database

The repository includes a small, version-controlled database in
[`PxApi.IntegrationTests/SampleDatabases/sample`](../PxApi.IntegrationTests/SampleDatabases/sample).
It contains two English-language PX tables with fictional values:

| Table | Dimensions | Cells |
|---|---|---|
| `flows` | 12 years, 2 measures | 24 |
| `observations` | 5 regions, 13 years, 1 measure | 65 |

These are generic test fixtures, not official statistics. They contain no real
organization, contact, geographic or source-system identifiers. The observations
table includes an "All regions" elimination value; explicitly filter
`REGION:code=*` when requesting every region. Unfiltered non-time dimensions
default to a single value; use `MEASURE:code=*` to retrieve both flow measures.

### Automated integration tests

From the repository root:

```bash
dotnet test PxApi.IntegrationTests/PxApi.IntegrationTests.csproj
```

The NUnit suite starts the real application pipeline through
`WebApplicationFactory<Program>` and a shared `HttpClient`. No listening port,
external services, credentials or separate startup command are required.
It checks discovery, metadata, every synthetic data cell, GET/POST filters,
CSV, cache clearing, HEAD/OPTIONS, expected errors and Swagger.

The factory clears default application configuration sources and loads only
[`appsettings.testing.json`](../PxApi.IntegrationTests/appsettings.testing.json),
with an absolute fixture path. Local base settings and application environment
overrides cannot introduce additional databases. Telemetry and search are disabled.
Fixtures and settings are copied only into integration-test output, not normal
API build/publish output.

The fixtures are nonparallel because application settings are static and cache
tests mutate shared state. Unit and integration projects run in separate test
processes. Adding the integration project to the solution includes it in the
existing solution-level CI test commands.

### Optional manual API session

Build the API, then launch it from the integration project's directory:

```bash
dotnet build PxApi/PxApi.csproj
cd PxApi.IntegrationTests
ASPNETCORE_ENVIRONMENT=testing DOTNET_ENVIRONMENT=testing \
  dotnet ../PxApi/bin/Debug/net10.0/PxApi.dll
```

The working directory is important: the database path is relative to it.
Use lowercase `testing` for case-sensitive configuration filenames. The API
listens at `http://localhost:5080`; Swagger UI is available at that address.
Use [`SampleDatabase.http`](../PxApi.IntegrationTests/SampleDatabase.http) for
interactive requests. Stop the process when finished.

The testing configuration enables local Debug application logs at repository-root
`agent_tmp/sample-database-testing/manual/nlog-YYYY-MM-DD.log`; audit logs and
telemetry remain disabled. Read these logs alongside endpoint responses when
debugging. For isolated sessions, override `LogOptions:Folder` with an absolute
path to a unique task-owned directory under `agent_tmp/`. Inspect Debug records,
warnings/errors and exception details, then stop the server and clean up only
that session's files. Integration tests verify log writing/reading and use
unique directories that are removed at teardown.

Manual startup uses normal ASP.NET Core configuration merging, so environment
overrides still apply. Do not use production credentials or enable external
services. Cache endpoints are unauthenticated in this local-only configuration.
For strictly isolated checks, prefer the automated suite.

When local networking is allowed in an agent sandbox but its proxy cannot reach
the sandbox's API listener, connect directly to loopback without changing global
proxy settings:

```bash
curl --noproxy localhost,127.0.0.1 --fail --silent --show-error \
  http://localhost:5080/health
```

This keeps both processes inside the sandbox. It does not enable local-network
access when sandbox policy forbids it.

## License
Apache License 2.0. See `docs/LICENSE.md`.