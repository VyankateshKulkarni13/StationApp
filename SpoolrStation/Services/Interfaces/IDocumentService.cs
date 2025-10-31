using SpoolrStation.Models;

namespace SpoolrStation.Services.Interfaces
{
    /// <summary>
    /// Interface for document streaming and management operations
    /// </summary>
    public interface IDocumentService
    {
        /// <summary>
        /// Gets streaming URL for a specific print job from Spoolr Core backend
        /// </summary>
        /// <param name="jobId">The print job ID</param>
        /// <returns>Streaming URL result with URL and expiry information</returns>
        Task<StreamingUrlResult> GetStreamingUrlAsync(long jobId);

        /// <summary>
        /// Streams document content directly into memory from the streaming URL
        /// </summary>
        /// <param name="streamingUrl">The temporary streaming URL from backend</param>
        /// <param name="jobId">Job ID for caching purposes</param>
        /// <returns>Document stream result with content in memory</returns>
        Task<DocumentStreamResult> StreamDocumentToMemoryAsync(string streamingUrl, long jobId);

        /// <summary>
        /// Gets document content for preview purposes (uses caching for efficiency)
        /// </summary>
        /// <param name="job">The print job containing document information</param>
        /// <returns>Document stream result for preview display</returns>
        Task<DocumentStreamResult> GetDocumentPreviewAsync(DocumentPrintJob job);

        /// <summary>
        /// Clears cached document for a specific job (called when job is completed)
        /// </summary>
        /// <param name="jobId">The job ID to clear from cache</param>
        void ClearDocumentCache(long jobId);

        /// <summary>
        /// Clears all cached documents (called on app shutdown or memory pressure)
        /// </summary>
        void ClearAllDocumentCache();

        /// <summary>
        /// Gets current memory usage of document cache in MB
        /// </summary>
        double GetCacheMemoryUsageMB();

        /// <summary>
        /// Validates if a streaming URL is likely still valid based on time
        /// </summary>
        /// <param name="urlObtainedAt">When the URL was obtained</param>
        /// <param name="expiryDuration">URL validity duration</param>
        /// <returns>True if URL should still be valid</returns>
        bool IsStreamingUrlValid(DateTime urlObtainedAt, TimeSpan expiryDuration);
        
        /// <summary>
        /// Determines the file type based on content type or file extension
        /// </summary>
        /// <param name="contentType">MIME content type</param>
        /// <param name="fileName">Original file name</param>
        /// <returns>Detected file type</returns>
        SupportedFileType DetectFileType(string contentType, string? fileName = null);
        
        /// <summary>
        /// Converts DOCX document to HTML for display in WebView2
        /// </summary>
        /// <param name="docxData">DOCX file data</param>
        /// <param name="jobId">Job ID for logging</param>
        /// <returns>HTML representation of the document</returns>
        Task<DocumentStreamResult> ConvertDocxToHtmlAsync(byte[] docxData, long jobId);
        
        /// <summary>
        /// Prepares image data for display by wrapping in HTML
        /// </summary>
        /// <param name="imageData">Image file data</param>
        /// <param name="contentType">Image MIME type</param>
        /// <param name="jobId">Job ID for logging</param>
        /// <param name="fileName">Original file name</param>
        /// <returns>HTML page with embedded image</returns>
        Task<DocumentStreamResult> PrepareImageForDisplayAsync(byte[] imageData, string contentType, long jobId, string? fileName = null);
        
        /// <summary>
        /// Verifies job ownership for authorization purposes
        /// </summary>
        /// <param name="jobId">The job ID to verify</param>
        /// <param name="trackingCode">The job tracking code</param>
        /// <returns>Job ownership verification result</returns>
        Task<JobOwnershipResult> VerifyJobOwnershipAsync(long jobId, string trackingCode);
    }
}
