using SpoolrStation.Models;
using SpoolrStation.Services.Interfaces;
using System.Net.Http;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Extensions.Http;
using System.Text.Json;
using System.IO;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Wordprocessing;
using System.Text;
using System.Net.Http.Headers;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace SpoolrStation.Services
{
    /// <summary>
    /// DocumentService handles all document streaming operations from Spoolr Core backend.
    /// Implements memory-only document handling - no local file storage.
    /// </summary>
    public class DocumentService : IDocumentService
    {
        private readonly HttpClient _httpClient;
        private readonly ILogger<DocumentService> _logger;
        private AuthService? _authService;
        private readonly IAsyncPolicy<HttpResponseMessage> _retryPolicy;
        private readonly Dictionary<long, CachedDocument> _documentCache;
        private readonly object _cacheLock = new();
        private const int MAX_CACHE_SIZE_MB = 100;
        private const int URL_EXPIRY_WARNING_MINUTES = 5;
        
        // Enhanced concurrency control and request synchronization
        private readonly ConcurrentDictionary<long, SemaphoreSlim> _jobRequestSemaphores = new();
        private readonly ConcurrentDictionary<long, TaskCompletionSource<StreamingUrlResult>> _pendingRequests = new();
        private readonly object _requestLock = new();
        
        // Request correlation and monitoring
        private long _requestIdCounter = 0;

        public DocumentService(HttpClient httpClient, ILogger<DocumentService> logger)
        {
            _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _documentCache = new Dictionary<long, CachedDocument>();
            
            // Configure enhanced retry policy with exponential backoff and jitter
            _retryPolicy = HttpPolicyExtensions
                .HandleTransientHttpError()
                .Or<TaskCanceledException>()
                .OrResult(r => 
                    r.StatusCode == System.Net.HttpStatusCode.Forbidden || 
                    r.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                .WaitAndRetryAsync(
                    retryCount: 5, // Increased retry count
                    sleepDurationProvider: retryAttempt => 
                    {
                        var baseDelay = TimeSpan.FromSeconds(Math.Pow(2, retryAttempt));
                        var jitter = TimeSpan.FromMilliseconds(Random.Shared.Next(0, 1000));
                        return baseDelay.Add(jitter); // Add jitter to prevent thundering herd
                    },
                    onRetry: (outcome, timespan, retryCount, context) =>
                    {
                        var correlationId = context.GetValueOrDefault("CorrelationId", "Unknown");
                        _logger.LogWarning("Retry attempt {RetryCount} for document operation (CorrelationId: {CorrelationId}) after {Delay}ms delay. Reason: {Reason}", 
                            retryCount, correlationId, timespan.TotalMilliseconds, outcome.Result?.StatusCode.ToString() ?? outcome.Exception?.Message);
                    });
        }

        public void SetAuthService(AuthService authService)
        {
            _authService = authService;
        }

        /// <summary>
        /// Pre-flight verification to ensure job ownership before attempting document access
        /// This prevents the "Access denied - job may not belong to your vendor" error
        /// </summary>
        /// <param name="jobId">The job ID to verify ownership for</param>
        /// <param name="trackingCode">The job tracking code (used as correlation ID)</param>
        /// <returns>True if job belongs to authenticated vendor, false otherwise</returns>
        public async Task<JobOwnershipResult> VerifyJobOwnershipAsync(long jobId, string trackingCode)
        {
            try
            {
                if (_authService?.CurrentSession == null || !_authService.CurrentSession.IsValid)
                {
                _logger.LogError("Cannot verify job ownership for {JobId}: no valid authentication session (TrackingCode: {TrackingCode})", 
                    jobId, trackingCode);
                    return JobOwnershipResult.CreateFailure("Authentication required", JobOwnershipFailureReason.NotAuthenticated);
                }

                _logger.LogInformation("Verifying job ownership for job {JobId} and vendor {VendorId} (TrackingCode: {TrackingCode})", 
                    jobId, _authService.CurrentSession.VendorId, trackingCode);

                // Make a lightweight request to verify job ownership
                var request = new HttpRequestMessage(HttpMethod.Head, $"/jobs/{jobId}/verify");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _authService.CurrentSession.JwtToken);
                request.Headers.Add("X-Correlation-Id", trackingCode);

                using var response = await _httpClient.SendAsync(request);
                
                if (response.IsSuccessStatusCode)
                {
                    _logger.LogDebug("Job ownership verified successfully for job {JobId} and vendor {VendorId} (TrackingCode: {TrackingCode})", 
                        jobId, _authService.CurrentSession.VendorId, trackingCode);
                    return JobOwnershipResult.CreateSuccess();
                }
                
                if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
                {
                    _logger.LogWarning("Job {JobId} does not belong to vendor {VendorId} (TrackingCode: {TrackingCode})", 
                        jobId, _authService.CurrentSession.VendorId, trackingCode);
                    return JobOwnershipResult.CreateFailure("Job does not belong to vendor", JobOwnershipFailureReason.OwnershipMismatch);
                }
                
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    _logger.LogWarning("Job {JobId} not found (TrackingCode: {TrackingCode})", jobId, trackingCode);
                    return JobOwnershipResult.CreateFailure("Job not found", JobOwnershipFailureReason.JobNotFound);
                }
                
                var errorContent = await response.Content.ReadAsStringAsync();
                _logger.LogError("Unexpected response during job ownership verification for job {JobId}: {StatusCode} - {Content} (TrackingCode: {TrackingCode})", 
                    jobId, response.StatusCode, errorContent, trackingCode);
                    
                return JobOwnershipResult.CreateFailure($"Verification failed: {response.StatusCode}", JobOwnershipFailureReason.UnknownError);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error verifying job ownership for job {JobId} (TrackingCode: {TrackingCode})", jobId, trackingCode);
                return JobOwnershipResult.CreateFailure($"Verification error: {ex.Message}", JobOwnershipFailureReason.NetworkError);
            }
        }
        
        /// <summary>
        /// Attempts to reassign a job to the current vendor to fix ownership issues
        /// </summary>
        /// <param name="jobId">The job ID to reassign</param>
        /// <param name="correlationId">Correlation ID for request tracking</param>
        /// <returns>True if reassignment was successful, false otherwise</returns>
        private async Task<bool> TryReassignJobAsync(long jobId, string correlationId = "")
        {
            try
            {
                if (_authService?.CurrentSession?.JwtToken == null)
                {
                    _logger.LogError("Cannot reassign job {JobId}: no authentication token", jobId);
                    return false;
                }
                
                _logger.LogInformation("Attempting to reassign job {JobId} to vendor {VendorId}", 
                    jobId, _authService.CurrentSession.VendorId);
                
                var request = new HttpRequestMessage(HttpMethod.Post, $"/jobs/{jobId}/reassign");
                request.Headers.Authorization = new AuthenticationHeaderValue(
                    "Bearer", _authService.CurrentSession.JwtToken);
                
                var response = await _httpClient.SendAsync(request);
                
                if (response.IsSuccessStatusCode)
                {
                    var jsonContent = await response.Content.ReadAsStringAsync();
                    _logger.LogInformation("Job {JobId} reassignment successful: {Response}", jobId, jsonContent);
                    return true;
                }
                else
                {
                    var errorContent = await response.Content.ReadAsStringAsync();
                    _logger.LogWarning("Job {JobId} reassignment failed: {StatusCode} - {Error}", 
                        jobId, response.StatusCode, errorContent);
                    return false;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error attempting to reassign job {JobId}", jobId);
                return false;
            }
        }
        
        /// <summary>
        /// Gets streaming URL for a specific print job from Spoolr Core backend
        /// Enhanced with pre-flight verification, request synchronization, and robust retry logic
        /// </summary>
        /// <param name="jobId">The print job ID</param>
        /// <returns>Streaming URL result with URL and expiry information</returns>
        public async Task<StreamingUrlResult> GetStreamingUrlAsync(long jobId)
        {
            var correlationId = GenerateCorrelationId();
            return await GetStreamingUrlAsync(jobId, correlationId, false);
        }

        /// <summary>
        /// Gets streaming URL for a specific print job from Spoolr Core backend
        /// Enhanced with pre-flight verification, request synchronization, and robust retry logic
        /// </summary>
        /// <param name="jobId">The print job ID</param>
        /// <param name="correlationId">Correlation ID for request tracking</param>
        /// <param name="isRetryAfterReassign">Whether this is a retry after job reassignment</param>
        /// <returns>Streaming URL result with URL and expiry information</returns>
        public async Task<StreamingUrlResult> GetStreamingUrlAsync(long jobId, string correlationId, bool isRetryAfterReassign = false)
        {
            Console.WriteLine($"=== DOCUMENT SERVICE: GetStreamingUrlAsync called for job {jobId} (CorrelationId: {correlationId}) ===");
            _logger.LogInformation("Starting streaming URL request for job {JobId} (CorrelationId: {CorrelationId}), IsRetry: {IsRetry}", jobId, correlationId, isRetryAfterReassign);
            
            // Use request synchronization to prevent concurrent requests for the same job
            return await ExecuteWithRequestSynchronization(jobId, correlationId, async () => 
                await GetStreamingUrlInternalAsync(jobId, correlationId, isRetryAfterReassign));
        }
        
        /// <summary>
        /// Internal implementation with comprehensive error handling and pre-flight verification
        /// </summary>
        private async Task<StreamingUrlResult> GetStreamingUrlInternalAsync(long jobId, string correlationId, bool isRetryAfterReassign = false)
        {
            var stopwatch = Stopwatch.StartNew();
            
            try
            {
                Console.WriteLine($"=== STATION APP: Requesting streaming URL for job {jobId} (CorrelationId: {correlationId}) ===");
                _logger.LogInformation("Requesting streaming URL for job {JobId} (CorrelationId: {CorrelationId})", jobId, correlationId);

                // Step 1: Verify authentication
                if (_authService?.CurrentSession == null || !_authService.CurrentSession.IsValid)
                {
                    Console.WriteLine($"STATION APP ERROR: Vendor not authenticated (CorrelationId: {correlationId})");
                    _logger.LogError("Cannot request streaming URL: vendor not authenticated (CorrelationId: {CorrelationId})", correlationId);
                    return StreamingUrlResult.CreateFailure("Authentication required - please log in");
                }

                // DEBUG: Log authentication details
                Console.WriteLine($"STATION APP: VendorId={_authService.CurrentSession.VendorId}, JwtToken exists={!string.IsNullOrEmpty(_authService.CurrentSession.JwtToken)}, Token length={_authService.CurrentSession.JwtToken?.Length ?? 0} (CorrelationId: {correlationId})");
                _logger.LogInformation("DEBUG: VendorId={VendorId}, JwtToken exists={HasToken}, Token length={TokenLength} (CorrelationId: {CorrelationId})", 
                    _authService.CurrentSession.VendorId,
                    !string.IsNullOrEmpty(_authService.CurrentSession.JwtToken),
                    _authService.CurrentSession.JwtToken?.Length ?? 0,
                    correlationId);
                    
                // Step 2: PRE-FLIGHT VERIFICATION - This is the key fix for the authorization issue!
                _logger.LogInformation("Performing pre-flight job ownership verification for job {JobId} (CorrelationId: {CorrelationId})", jobId, correlationId);
                var ownershipResult = await VerifyJobOwnershipAsync(jobId, correlationId);
                
                if (!ownershipResult.Success)
                {
                    _logger.LogWarning("Pre-flight verification failed for job {JobId}: {Reason} (CorrelationId: {CorrelationId})", 
                        jobId, ownershipResult.ErrorMessage, correlationId);
                        
                    // If it's an ownership mismatch, try to reassign the job
                    if (ownershipResult.FailureReason == JobOwnershipFailureReason.OwnershipMismatch)
                    {
                        _logger.LogInformation("Attempting automatic job reassignment for job {JobId} (CorrelationId: {CorrelationId})", jobId, correlationId);
                        
                        var reassignSuccess = await TryReassignJobAsync(jobId, correlationId);
                        if (reassignSuccess)
                        {
                            _logger.LogInformation("Job reassignment successful, retrying ownership verification (CorrelationId: {CorrelationId})", correlationId);
                            
                            // Wait a moment for database consistency
                            await Task.Delay(500);
                            
                            // Re-verify ownership after reassignment
                            ownershipResult = await VerifyJobOwnershipAsync(jobId, correlationId);
                            if (!ownershipResult.Success)
                            {
                                _logger.LogError("Job ownership verification still failed after reassignment (CorrelationId: {CorrelationId})", correlationId);
                                return StreamingUrlResult.CreateFailure($"Job ownership verification failed: {ownershipResult.ErrorMessage}");
                            }
                        }
                        else
                        {
                            _logger.LogError("Job reassignment failed for job {JobId} (CorrelationId: {CorrelationId})", jobId, correlationId);
                            return StreamingUrlResult.CreateFailure("Job does not belong to your vendor account and reassignment failed");
                        }
                    }
                    else
                    {
                        return StreamingUrlResult.CreateFailure($"Pre-flight verification failed: {ownershipResult.ErrorMessage}");
                    }
                }
                
                _logger.LogInformation("Pre-flight verification successful, proceeding with streaming URL request (CorrelationId: {CorrelationId})", correlationId);
                
                // Step 3: Make the actual streaming URL request with retry policy

                var response = await _retryPolicy.ExecuteAsync(async () =>
                {
                    var request = new HttpRequestMessage(HttpMethod.Get, $"/jobs/{jobId}/file");
                    
                    // Add JWT authentication header
                    request.Headers.Authorization = new AuthenticationHeaderValue(
                        "Bearer", _authService.CurrentSession.JwtToken);
                    
                    // DEBUG: Log request details  
                    Console.WriteLine($"STATION APP: Making request to: {request.RequestUri}");
                    Console.WriteLine($"STATION APP: Auth Header: {request.Headers.Authorization}");
                    Console.WriteLine($"STATION APP: Base Address: {_httpClient.BaseAddress}");
                    _logger.LogInformation("DEBUG: Requesting URL={Url}, Auth Header={AuthHeader}", 
                        request.RequestUri?.ToString(),
                        request.Headers.Authorization?.ToString());
                    
                    return await _httpClient.SendAsync(request);
                });

                if (!response.IsSuccessStatusCode)
                {
                    var errorContent = await response.Content.ReadAsStringAsync();
                    
                    // DEBUG: Enhanced error logging
                    _logger.LogError("STREAMING URL REQUEST FAILED:");
                    _logger.LogError("  JobId: {JobId}", jobId);
                    _logger.LogError("  Status: {StatusCode} ({StatusText})", response.StatusCode, response.ReasonPhrase);
                    _logger.LogError("  Response: {ErrorContent}", errorContent);
                    _logger.LogError("  RequestUri: {RequestUri}", response.RequestMessage?.RequestUri);
                    _logger.LogError("  VendorId from JWT: {VendorId}", _authService.CurrentSession.VendorId);
                    
                    // Check if this is an authentication issue
                    if (response.StatusCode == System.Net.HttpStatusCode.Unauthorized)
                    {
                        return StreamingUrlResult.CreateFailure("Authentication failed - please log in again");
                    }
                    else if (response.StatusCode == System.Net.HttpStatusCode.Forbidden)
                    {
                        // Only attempt reassignment if this is not already a retry
                        if (!isRetryAfterReassign)
                        {
                            // This likely indicates a vendor-job ownership mismatch
                            // Try to automatically reassign the job to the current vendor
                            _logger.LogWarning("Job {JobId} ownership mismatch detected. Attempting automatic reassignment to vendor {VendorId}", 
                                jobId, _authService.CurrentSession.VendorId);
                            
                            var reassignResult = await TryReassignJobAsync(jobId, correlationId);
                            if (reassignResult)
                            {
                                _logger.LogInformation("Successfully reassigned job {JobId}. Retrying streaming URL request.", jobId);
                                
                                // Retry the original request after reassignment (with retry flag to prevent recursion)
                                return await GetStreamingUrlAsync(jobId, correlationId, true);
                            }
                            else
                            {
                                _logger.LogError("Failed to reassign job {JobId}. Manual intervention may be required.", jobId);
                            }
                        }
                        else
                        {
                            _logger.LogError("Job {JobId} still has access issues after reassignment attempt.", jobId);
                        }
                        
                        return StreamingUrlResult.CreateFailure($"Access denied - job {jobId} may not belong to your vendor account");
                    }
                    
                    return StreamingUrlResult.CreateFailure($"Backend error: {response.StatusCode}");
                }

                var jsonContent = await response.Content.ReadAsStringAsync();
                var apiResponse = JsonSerializer.Deserialize<StreamingUrlApiResponse>(jsonContent, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });

                if (apiResponse?.Success != true || string.IsNullOrEmpty(apiResponse.StreamingUrl))
                {
                    _logger.LogError("Invalid streaming URL response for job {JobId}: {Response}", jobId, jsonContent);
                    return StreamingUrlResult.CreateFailure("Invalid response from backend");
                }

                _logger.LogInformation("Successfully obtained streaming URL for job {JobId}, expires in {ExpiryMinutes} minutes", 
                    jobId, apiResponse.ExpiryMinutes);

                return StreamingUrlResult.CreateSuccess(
                    apiResponse.StreamingUrl,
                    TimeSpan.FromMinutes(apiResponse.ExpiryMinutes ?? 30),
                    apiResponse.Instructions ?? "Stream document to memory for printing"
                );
            }
            catch (HttpRequestException ex)
            {
                _logger.LogError(ex, "Network error while getting streaming URL for job {JobId}", jobId);
                return StreamingUrlResult.CreateFailure($"Network error: {ex.Message}");
            }
            catch (TaskCanceledException ex)
            {
                _logger.LogError(ex, "Timeout while getting streaming URL for job {JobId}", jobId);
                return StreamingUrlResult.CreateFailure("Request timeout - please try again");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error while getting streaming URL for job {JobId}", jobId);
                return StreamingUrlResult.CreateFailure($"Unexpected error: {ex.Message}");
            }
        }

        /// <summary>
        /// Streams document content directly into memory from the streaming URL
        /// </summary>
        /// <param name="streamingUrl">The temporary streaming URL from backend</param>
        /// <param name="jobId">Job ID for caching purposes</param>
        /// <returns>Document stream result with content in memory</returns>
        public async Task<DocumentStreamResult> StreamDocumentToMemoryAsync(string streamingUrl, long jobId)
        {
            try
            {
                _logger.LogInformation("Streaming document from URL for job {JobId}", jobId);

                // Check cache first
                lock (_cacheLock)
                {
                    if (_documentCache.TryGetValue(jobId, out var cachedDoc) && cachedDoc.IsValid)
                    {
                        _logger.LogInformation("Returning cached document for job {JobId}", jobId);
                        return DocumentStreamResult.CreateSuccess(cachedDoc.Data, cachedDoc.ContentType);
                    }
                }
                
                // Handle local file URLs for testing (file:// or local path)
                if (streamingUrl.StartsWith("file://") || File.Exists(streamingUrl))
                {
                    return await StreamLocalFileAsync(streamingUrl, jobId);
                }

                var response = await _retryPolicy.ExecuteAsync(async () =>
                {
                    return await _httpClient.GetAsync(streamingUrl);
                });

                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogError("Failed to stream document for job {JobId}: {StatusCode}", jobId, response.StatusCode);
                    
                    if (response.StatusCode == System.Net.HttpStatusCode.NotFound || 
                        response.StatusCode == System.Net.HttpStatusCode.Forbidden)
                    {
                        return DocumentStreamResult.CreateFailure("Streaming URL has expired - please refresh");
                    }
                    
                    return DocumentStreamResult.CreateFailure($"Failed to download document: {response.StatusCode}");
                }

                var documentData = await response.Content.ReadAsByteArrayAsync();
                var contentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";

                _logger.LogInformation("Successfully streamed document for job {JobId}: {Size} bytes, type: {ContentType}", 
                    jobId, documentData.Length, contentType);

                // Cache the document in memory
                CacheDocument(jobId, documentData, contentType);

                return DocumentStreamResult.CreateSuccess(documentData, contentType);
            }
            catch (HttpRequestException ex)
            {
                _logger.LogError(ex, "Network error while streaming document for job {JobId}", jobId);
                return DocumentStreamResult.CreateFailure($"Network error: {ex.Message}");
            }
            catch (TaskCanceledException ex)
            {
                _logger.LogError(ex, "Timeout while streaming document for job {JobId}", jobId);
                return DocumentStreamResult.CreateFailure("Download timeout - please try again");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error while streaming document for job {JobId}", jobId);
                return DocumentStreamResult.CreateFailure($"Unexpected error: {ex.Message}");
            }
        }

        /// <summary>
        /// Gets document content for preview purposes (uses caching for efficiency)
        /// </summary>
        /// <param name="job">The print job containing document information</param>
        /// <returns>Document stream result for preview display</returns>
        public async Task<DocumentStreamResult> GetDocumentPreviewAsync(DocumentPrintJob job)
        {
            try
            {
                _logger.LogInformation("Getting document preview for job {JobId}", job.JobId);

                // If we don't have a streaming URL, get one first
                if (string.IsNullOrEmpty(job.StreamingUrl))
                {
                    var urlResult = await GetStreamingUrlAsync(job.JobId);
                    if (!urlResult.Success)
                    {
                        return DocumentStreamResult.CreateFailure($"Could not get streaming URL: {urlResult.ErrorMessage}");
                    }
                    job.StreamingUrl = urlResult.StreamingUrl;
                }

                // Stream the document
                return await StreamDocumentToMemoryAsync(job.StreamingUrl, job.JobId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error getting document preview for job {JobId}", job.JobId);
                return DocumentStreamResult.CreateFailure($"Preview error: {ex.Message}");
            }
        }

        /// <summary>
        /// Clears cached document for a specific job (called when job is completed)
        /// </summary>
        /// <param name="jobId">The job ID to clear from cache</param>
        public void ClearDocumentCache(long jobId)
        {
            lock (_cacheLock)
            {
                if (_documentCache.Remove(jobId))
                {
                    _logger.LogInformation("Cleared document cache for job {JobId}", jobId);
                }
            }
        }

        /// <summary>
        /// Clears all cached documents (called on app shutdown or memory pressure)
        /// </summary>
        public void ClearAllDocumentCache()
        {
            lock (_cacheLock)
            {
                var count = _documentCache.Count;
                _documentCache.Clear();
                _logger.LogInformation("Cleared all document cache entries ({Count} documents)", count);
            }
        }

        /// <summary>
        /// Gets current memory usage of document cache in MB
        /// </summary>
        public double GetCacheMemoryUsageMB()
        {
            lock (_cacheLock)
            {
                var totalBytes = _documentCache.Values.Sum(doc => doc.Data.Length);
                return totalBytes / (1024.0 * 1024.0);
            }
        }

        /// <summary>
        /// Validates if a streaming URL is likely still valid based on time
        /// </summary>
        /// <param name="urlObtainedAt">When the URL was obtained</param>
        /// <param name="expiryDuration">URL validity duration</param>
        /// <returns>True if URL should still be valid</returns>
        public bool IsStreamingUrlValid(DateTime urlObtainedAt, TimeSpan expiryDuration)
        {
            var expiryTime = urlObtainedAt.Add(expiryDuration);
            var warningTime = expiryTime.Subtract(TimeSpan.FromMinutes(URL_EXPIRY_WARNING_MINUTES));
            
            return DateTime.Now < warningTime;
        }
        
        /// <summary>
        /// Determines the file type based on content type or file extension
        /// </summary>
        /// <param name="contentType">MIME content type</param>
        /// <param name="fileName">Original file name</param>
        /// <returns>Detected file type</returns>
        public SupportedFileType DetectFileType(string contentType, string? fileName = null)
        {
            _logger.LogInformation("Detecting file type from ContentType: '{ContentType}', FileName: '{FileName}'", contentType, fileName ?? "N/A");
            
            // Check content type first (most reliable)
            switch (contentType?.ToLower())
            {
                case "application/pdf":
                    _logger.LogInformation("Detected file type: PDF (from content-type)");
                    return SupportedFileType.PDF;
                    
                case "application/vnd.openxmlformats-officedocument.wordprocessingml.document":
                case "application/msword":
                    _logger.LogInformation("Detected file type: DOCX (from content-type)");
                    return SupportedFileType.DOCX;
                    
                case "image/jpeg":
                    _logger.LogInformation("Detected file type: JPG (from content-type)");
                    return SupportedFileType.JPG;
                    
                case "image/png":
                    _logger.LogInformation("Detected file type: PNG (from content-type)");
                    return SupportedFileType.PNG;
            }
            
            // Fallback to file extension if content type is generic
            if (!string.IsNullOrEmpty(fileName))
            {
                var extension = Path.GetExtension(fileName).ToLower();
                var detectedType = extension switch
                {
                    ".pdf" => SupportedFileType.PDF,
                    ".docx" => SupportedFileType.DOCX,
                    ".doc" => SupportedFileType.DOCX,
                    ".jpg" or ".jpeg" => SupportedFileType.JPG,
                    ".png" => SupportedFileType.PNG,
                    _ => SupportedFileType.PDF // Default fallback
                };
                
                _logger.LogInformation("Detected file type: {FileType} (from file extension '{Extension}')", detectedType, extension);
                return detectedType;
            }
            
            _logger.LogWarning("Could not determine file type, defaulting to PDF");
            return SupportedFileType.PDF;
        }
        
        /// <summary>
        /// Converts DOCX document to HTML for display in WebView2
        /// </summary>
        /// <param name="docxData">DOCX file data</param>
        /// <param name="jobId">Job ID for logging</param>
        /// <returns>HTML representation of the document</returns>
        public async Task<DocumentStreamResult> ConvertDocxToHtmlAsync(byte[] docxData, long jobId)
        {
            try
            {
                _logger.LogInformation("Converting DOCX to HTML for job {JobId}: {Size} bytes", jobId, docxData.Length);
                
                using var memoryStream = new MemoryStream(docxData);
                using var wordDocument = WordprocessingDocument.Open(memoryStream, false);
                
                if (wordDocument.MainDocumentPart == null)
                {
                    throw new InvalidOperationException("DOCX document has no main document part");
                }
                
                var body = wordDocument.MainDocumentPart.Document.Body;
                if (body == null)
                {
                    throw new InvalidOperationException("DOCX document has no body content");
                }
                
                var htmlBuilder = new StringBuilder();
                htmlBuilder.AppendLine("<!DOCTYPE html>");
                htmlBuilder.AppendLine("<html>");
                htmlBuilder.AppendLine("<head>");
                htmlBuilder.AppendLine("    <meta charset='utf-8'>");
                htmlBuilder.AppendLine("    <title>Document Preview</title>");
                htmlBuilder.AppendLine("    <style>");
                htmlBuilder.AppendLine("        body { font-family: 'Segoe UI', sans-serif; margin: 20px; line-height: 1.6; }");
                htmlBuilder.AppendLine("        p { margin: 0.5em 0; }");
                htmlBuilder.AppendLine("        h1, h2, h3 { color: #2c3e50; }");
                htmlBuilder.AppendLine("        .center { text-align: center; }");
                htmlBuilder.AppendLine("        .bold { font-weight: bold; }");
                htmlBuilder.AppendLine("    </style>");
                htmlBuilder.AppendLine("</head>");
                htmlBuilder.AppendLine("<body>");
                
                // Extract text content from paragraphs
                foreach (var paragraph in body.Elements<Paragraph>())
                {
                    var paragraphText = paragraph.InnerText.Trim();
                    if (!string.IsNullOrEmpty(paragraphText))
                    {
                        // Check for formatting (basic)
                        var isCentered = paragraph.ParagraphProperties?.Justification?.Val?.ToString().Contains("center") == true;
                        var isBold = paragraph.Descendants<Bold>().Any();
                        
                        var cssClass = string.Empty;
                        if (isCentered) cssClass += "center ";
                        if (isBold) cssClass += "bold ";
                        
                        if (!string.IsNullOrEmpty(cssClass))
                        {
                            htmlBuilder.AppendLine($"    <p class='{cssClass.Trim()}'>{System.Web.HttpUtility.HtmlEncode(paragraphText)}</p>");
                        }
                        else
                        {
                            htmlBuilder.AppendLine($"    <p>{System.Web.HttpUtility.HtmlEncode(paragraphText)}</p>");
                        }
                    }
                }
                
                htmlBuilder.AppendLine("</body>");
                htmlBuilder.AppendLine("</html>");
                
                var htmlContent = htmlBuilder.ToString();
                var htmlBytes = Encoding.UTF8.GetBytes(htmlContent);
                
                _logger.LogInformation("Successfully converted DOCX to HTML for job {JobId}: {HtmlSize} bytes", jobId, htmlBytes.Length);
                
                return DocumentStreamResult.CreateSuccess(htmlBytes, "text/html");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error converting DOCX to HTML for job {JobId}", jobId);
                return DocumentStreamResult.CreateFailure($"DOCX conversion failed: {ex.Message}");
            }
        }
        
        /// <summary>
        /// Prepares image data for display by wrapping in HTML
        /// </summary>
        /// <param name="imageData">Image file data</param>
        /// <param name="contentType">Image MIME type</param>
        /// <param name="jobId">Job ID for logging</param>
        /// <param name="fileName">Original file name</param>
        /// <returns>HTML page with embedded image</returns>
        public async Task<DocumentStreamResult> PrepareImageForDisplayAsync(byte[] imageData, string contentType, long jobId, string? fileName = null)
        {
            try
            {
                _logger.LogInformation("Preparing image for display - Job {JobId}: {Size} bytes, type: {ContentType}", jobId, imageData.Length, contentType);
                
                var base64Image = Convert.ToBase64String(imageData);
                var dataUri = $"data:{contentType};base64,{base64Image}";
                
                var htmlBuilder = new StringBuilder();
                htmlBuilder.AppendLine("<!DOCTYPE html>");
                htmlBuilder.AppendLine("<html>");
                htmlBuilder.AppendLine("<head>");
                htmlBuilder.AppendLine("    <meta charset='utf-8'>");
                htmlBuilder.AppendLine($"    <title>{fileName ?? "Image Preview"}</title>");
                htmlBuilder.AppendLine("    <style>");
                htmlBuilder.AppendLine("        body { margin: 0; padding: 20px; background: #f0f0f0; display: flex; justify-content: center; align-items: center; min-height: 100vh; }");
                htmlBuilder.AppendLine("        .image-container { background: white; padding: 20px; border-radius: 8px; box-shadow: 0 2px 10px rgba(0,0,0,0.1); }");
                htmlBuilder.AppendLine("        img { max-width: 100%; max-height: 80vh; object-fit: contain; display: block; }");
                htmlBuilder.AppendLine("        .filename { text-align: center; margin-bottom: 10px; color: #666; font-family: 'Segoe UI', sans-serif; }");
                htmlBuilder.AppendLine("    </style>");
                htmlBuilder.AppendLine("</head>");
                htmlBuilder.AppendLine("<body>");
                htmlBuilder.AppendLine("    <div class='image-container'>");
                
                if (!string.IsNullOrEmpty(fileName))
                {
                    htmlBuilder.AppendLine($"        <div class='filename'>{System.Web.HttpUtility.HtmlEncode(fileName)}</div>");
                }
                
                htmlBuilder.AppendLine($"        <img src='{dataUri}' alt='Document Image' />");
                htmlBuilder.AppendLine("    </div>");
                htmlBuilder.AppendLine("</body>");
                htmlBuilder.AppendLine("</html>");
                
                var htmlContent = htmlBuilder.ToString();
                var htmlBytes = Encoding.UTF8.GetBytes(htmlContent);
                
                _logger.LogInformation("Successfully prepared image for display - Job {JobId}: {HtmlSize} bytes HTML", jobId, htmlBytes.Length);
                
                return DocumentStreamResult.CreateSuccess(htmlBytes, "text/html");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error preparing image for display - Job {JobId}", jobId);
                return DocumentStreamResult.CreateFailure($"Image preparation failed: {ex.Message}");
            }
        }
        
        /// <summary>
        /// Streams a local file for testing purposes
        /// </summary>
        private async Task<DocumentStreamResult> StreamLocalFileAsync(string filePath, long jobId)
        {
            try
            {
                // Remove file:// prefix if present
                if (filePath.StartsWith("file://"))
                {
                    filePath = filePath.Substring(7).Replace('/', '\\');
                }
                
                if (!File.Exists(filePath))
                {
                    _logger.LogError("Local test file not found: {FilePath}", filePath);
                    return DocumentStreamResult.CreateFailure($"Test file not found: {Path.GetFileName(filePath)}");
                }
                
                _logger.LogInformation("Reading local test file: {FilePath}", filePath);
                
                var documentData = await File.ReadAllBytesAsync(filePath);
                var extension = Path.GetExtension(filePath).ToLower();
                
                var contentType = extension switch
                {
                    ".pdf" => "application/pdf",
                    ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
                    ".doc" => "application/msword",
                    ".html" => "text/html",
                    ".txt" => "text/plain",
                    ".jpg" or ".jpeg" => "image/jpeg",
                    ".png" => "image/png",
                    ".gif" => "image/gif",
                    ".bmp" => "image/bmp",
                    _ => "text/html" // Default for .html test files
                };
                
                _logger.LogInformation("Successfully loaded local test file for job {JobId}: {Size} bytes, type: {ContentType}", 
                    jobId, documentData.Length, contentType);
                
                // Cache the document in memory
                CacheDocument(jobId, documentData, contentType);
                
                return DocumentStreamResult.CreateSuccess(documentData, contentType);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error reading local test file: {FilePath}", filePath);
                return DocumentStreamResult.CreateFailure($"Failed to read test file: {ex.Message}");
            }
        }

        private void CacheDocument(long jobId, byte[] data, string contentType)
        {
            lock (_cacheLock)
            {
                // Check cache size and evict oldest if necessary
                while (GetCacheMemoryUsageMB() > MAX_CACHE_SIZE_MB && _documentCache.Count > 0)
                {
                    var oldestJob = _documentCache.OrderBy(kvp => kvp.Value.CachedAt).First();
                    _documentCache.Remove(oldestJob.Key);
                    _logger.LogInformation("Evicted document cache for job {JobId} due to memory limit", oldestJob.Key);
                }

                // Add new document to cache
                _documentCache[jobId] = new CachedDocument
                {
                    Data = data,
                    ContentType = contentType,
                    CachedAt = DateTime.Now
                };

                _logger.LogDebug("Cached document for job {JobId}: {Size} bytes", jobId, data.Length);
            }
        }

    /// <summary>
    /// Generates a unique correlation ID for request tracking
    /// </summary>
    private string GenerateCorrelationId()
    {
        var requestId = Interlocked.Increment(ref _requestIdCounter);
        return $"DOC-{DateTime.UtcNow:yyyyMMddHHmmss}-{requestId:D6}";
    }
    
    /// <summary>
    /// Executes a request with synchronization to prevent concurrent requests for the same job
    /// </summary>
    private async Task<StreamingUrlResult> ExecuteWithRequestSynchronization(long jobId, string correlationId, Func<Task<StreamingUrlResult>> operation)
    {
        // Check for existing pending request
        if (_pendingRequests.TryGetValue(jobId, out var existingRequest))
        {
            _logger.LogDebug("Found existing request for job {JobId}, waiting for completion (CorrelationId: {CorrelationId})", jobId, correlationId);
            return await existingRequest.Task;
        }
        
        // Create new request completion source
        var tcs = new TaskCompletionSource<StreamingUrlResult>();
        
        if (!_pendingRequests.TryAdd(jobId, tcs))
        {
            // Another thread added a request, wait for it
            if (_pendingRequests.TryGetValue(jobId, out var newExistingRequest))
            {
                _logger.LogDebug("Another request was created for job {JobId}, waiting for completion (CorrelationId: {CorrelationId})", jobId, correlationId);
                return await newExistingRequest.Task;
            }
        }
        
        try
        {
            _logger.LogDebug("Executing request for job {JobId} (CorrelationId: {CorrelationId})", jobId, correlationId);
            var result = await operation();
            tcs.SetResult(result);
            return result;
        }
        catch (Exception ex)
        {
            var failureResult = StreamingUrlResult.CreateFailure($"Request execution error: {ex.Message}");
            tcs.SetResult(failureResult);
            return failureResult;
        }
        finally
        {
            _pendingRequests.TryRemove(jobId, out _);
        }
    }
    
    /// <summary>
    /// Represents a cached document in memory
    /// </summary>
    private class CachedDocument
    {
        public byte[] Data { get; set; } = Array.Empty<byte>();
        public string ContentType { get; set; } = string.Empty;
        public DateTime CachedAt { get; set; } = DateTime.Now;

        // Documents are considered valid for 25 minutes (5 minutes before URL expiry)
        public bool IsValid => DateTime.Now.Subtract(CachedAt).TotalMinutes < 25;
    }
    }

    /// <summary>
    /// Represents the result of requesting a streaming URL from the backend
    /// </summary>
    public class StreamingUrlResult
    {
        public bool Success { get; init; }
        public string ErrorMessage { get; init; } = string.Empty;
        public string StreamingUrl { get; init; } = string.Empty;
        public TimeSpan ExpiryDuration { get; init; } = TimeSpan.FromMinutes(30);
        public string Instructions { get; init; } = string.Empty;
        public DateTime ObtainedAt { get; init; } = DateTime.Now;

        public static StreamingUrlResult CreateSuccess(string streamingUrl, TimeSpan expiryDuration, string instructions)
        {
            return new StreamingUrlResult
            {
                Success = true,
                StreamingUrl = streamingUrl,
                ExpiryDuration = expiryDuration,
                Instructions = instructions
            };
        }

        public static StreamingUrlResult CreateFailure(string errorMessage)
        {
            return new StreamingUrlResult
            {
                Success = false,
                ErrorMessage = errorMessage
            };
        }
    }

    /// <summary>
    /// API response model for streaming URL requests
    /// </summary>
    internal class StreamingUrlApiResponse
    {
        public bool Success { get; set; }
        public string StreamingUrl { get; set; } = string.Empty;
        public int? ExpiryMinutes { get; set; }
        public string Instructions { get; set; } = string.Empty;
        public long JobId { get; set; }
    }
}