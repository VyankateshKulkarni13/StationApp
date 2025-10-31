using System.ComponentModel;
using System.Windows.Input;
using SpoolrStation.Models;
using SpoolrStation.Services.Interfaces;
using System.IO;
using Microsoft.Extensions.Logging;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Text;
using System.Web;
using System.Windows;
using System.Linq;
using SpoolrStation.Services;
using System.Collections.ObjectModel;

namespace SpoolrStation.ViewModels
{
    /// <summary>
    /// ViewModel for DocumentPreviewWindow - handles document preview and print job operations
    /// </summary>
    public class DocumentPreviewViewModel : INotifyPropertyChanged, IDisposable
    {
        private readonly IDocumentService _documentService;
        private readonly IPdfDocumentRenderer _pdfRenderer;
        private readonly ILogger<DocumentPreviewViewModel> _logger;
        private DocumentPrintJob _job;
        private bool _canPrint = true;
        private bool _isLoading = false;
        private string _loadingMessage = "Loading document...";
        private string? _documentDataUrl;
        private BitmapImage? _documentImage;
        private string _errorMessage = string.Empty;
        private int _currentPage = 1;
        private int _totalPages = 1;
        private double _zoomLevel = 1.0;
        private bool _isPdfDocument = false;
        private BitmapImage[]? _pdfPages;
        private readonly List<double> _zoomLevels = new() { 0.25, 0.5, 0.75, 1.0, 1.25, 1.5, 2.0, 3.0, 4.0 };
        private int _currentZoomIndex = 3; // Default to 1.0 (100%)
        
        // Printer selection
        private ObservableCollection<SimplePrinter> _availablePrinters = new();
        private SimplePrinter? _selectedPrinter;

        public DocumentPreviewViewModel(DocumentPrintJob job, IDocumentService documentService, IPdfDocumentRenderer pdfRenderer, ILogger<DocumentPreviewViewModel> logger)
        {
            _job = job ?? throw new ArgumentNullException(nameof(job));
            _documentService = documentService ?? throw new ArgumentNullException(nameof(documentService));
            _pdfRenderer = pdfRenderer ?? throw new ArgumentNullException(nameof(pdfRenderer));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            
            // Initialize commands
            PrintCommand = new RelayCommand(ExecutePrint, CanExecutePrint);
            RejectJobCommand = new RelayCommand(ExecuteRejectJob);
            RefreshPreviewCommand = new RelayCommand(ExecuteRefreshPreview);
            PreviousPageCommand = new RelayCommand(ExecutePreviousPage);
            NextPageCommand = new RelayCommand(ExecuteNextPage);
            ZoomInCommand = new RelayCommand(ExecuteZoomIn);
            ZoomOutCommand = new RelayCommand(ExecuteZoomOut);
            FitToWidthCommand = new RelayCommand(ExecuteFitToWidth);
            
            // Start loading document and printers immediately
            _ = Task.Run(LoadDocumentAsync);
            _ = Task.Run(LoadAvailablePrintersAsync);
        }

        #region Properties

        public DocumentPrintJob Job
        {
            get => _job;
            set => SetProperty(ref _job, value);
        }

        public bool CanPrint
        {
            get => _canPrint;
            set => SetProperty(ref _canPrint, value);
        }

        public bool IsLoading
        {
            get => _isLoading;
            set => SetProperty(ref _isLoading, value);
        }

        public string LoadingMessage
        {
            get => _loadingMessage;
            set => SetProperty(ref _loadingMessage, value);
        }

        public string? DocumentDataUrl
        {
            get => _documentDataUrl;
            set => SetProperty(ref _documentDataUrl, value);
        }

        public BitmapImage? DocumentImage
        {
            get => _documentImage;
            set => SetProperty(ref _documentImage, value);
        }

        public string ErrorMessage
        {
            get => _errorMessage;
            set => SetProperty(ref _errorMessage, value);
        }

        public int CurrentPage
        {
            get => _currentPage;
            set 
            {
                if (SetProperty(ref _currentPage, value))
                {
                    UpdateCurrentPdfPage();
                }
            }
        }

        public int TotalPages
        {
            get => _totalPages;
            set => SetProperty(ref _totalPages, value);
        }

        public double ZoomLevel
        {
            get => _zoomLevel;
            set => SetProperty(ref _zoomLevel, value);
        }

        public bool HasError => !string.IsNullOrEmpty(ErrorMessage);
        public bool HasDocument => DocumentDataUrl != null || DocumentImage != null || _pdfPages != null;
        public bool CanNavigatePages => TotalPages > 1;
        public bool IsPdfDocument
        {
            get => _isPdfDocument;
            set => SetProperty(ref _isPdfDocument, value);
        }

        public string ZoomLevelText => $"{(ZoomLevel * 100):0}%";
        public bool CanZoomIn => _currentZoomIndex < _zoomLevels.Count - 1;
        public bool CanZoomOut => _currentZoomIndex > 0;
        public bool CanNavigatePrevious => IsPdfDocument && CurrentPage > 1;
        public bool CanNavigateNext => IsPdfDocument && CurrentPage < TotalPages;
        
        /// <summary>
        /// Available printers for selection
        /// </summary>
        public ObservableCollection<SimplePrinter> AvailablePrinters
        {
            get => _availablePrinters;
            set => SetProperty(ref _availablePrinters, value);
        }
        
        /// <summary>
        /// Currently selected printer
        /// </summary>
        public SimplePrinter? SelectedPrinter
        {
            get => _selectedPrinter;
            set
            {
                if (SetProperty(ref _selectedPrinter, value))
                {
                    OnPropertyChanged(nameof(HasSelectedPrinter));
                    OnPropertyChanged(nameof(SelectedPrinterName));
                }
            }
        }
        
        /// <summary>
        /// Whether a printer is selected
        /// </summary>
        public bool HasSelectedPrinter => _selectedPrinter != null;
        
        /// <summary>
        /// Name of selected printer for display
        /// </summary>
        public string SelectedPrinterName => _selectedPrinter?.DisplayName ?? "No printer selected";

        #endregion

        #region Commands

        public ICommand PrintCommand { get; }
        public ICommand RejectJobCommand { get; }
        public ICommand RefreshPreviewCommand { get; }
        public ICommand PreviousPageCommand { get; }
        public ICommand NextPageCommand { get; }
        public ICommand ZoomInCommand { get; }
        public ICommand ZoomOutCommand { get; }
        public ICommand FitToWidthCommand { get; }

        #endregion

        #region Command Implementations

        private void ExecutePrint()
        {
            try
            {
                IsLoading = true;
                LoadingMessage = "Preparing print job...";
                CanPrint = false;

                _logger.LogInformation("Print button clicked for job {JobId}", Job.JobId);
                
                // Check if a printer is selected
                if (SelectedPrinter == null || !SelectedPrinter.IsOnline)
                {
                    var errorMsg = SelectedPrinter == null 
                        ? "Please select a printer before printing."
                        : $"Selected printer '{SelectedPrinter.DisplayName}' is not available.";
                    
                    System.Windows.MessageBox.Show(errorMsg, "Printer Selection Required", 
                        System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
                    return;
                }
                
                // Show print confirmation with selected printer
                var message = $"Print job ready to send!\n\n" +
                             $"Job: {Job.OriginalFileName}\n" +
                             $"Specifications: {Job.PrintSpecs.GetSpecificationsSummary()}\n" +
                             $"Selected Printer: {SelectedPrinter.DisplayName} {SelectedPrinter.StatusIcon}\n\n" +
                             $"(Dummy implementation - actual printing will be added later)";
                
                System.Windows.MessageBox.Show(message, "Print Job Sent", 
                    System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
                
                _logger.LogInformation("Print job {JobId} marked for printing to printer {PrinterName} (dummy implementation)", 
                    Job.JobId, SelectedPrinter.PrinterName);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error preparing print job");
                System.Windows.MessageBox.Show($"Error preparing print job: {ex.Message}", 
                    "Print Error", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Error);
            }
            finally
            {
                IsLoading = false;
                LoadingMessage = "Document loaded successfully";
                CanPrint = true;
            }
        }

        private bool CanExecutePrint()
        {
            return _canPrint && !_isLoading;
        }

        private void ExecuteRejectJob()
        {
            // TODO: Implement reject job logic
        }

        private void ExecuteRefreshPreview()
        {
            _ = Task.Run(LoadDocumentAsync);
        }

        private void ExecutePreviousPage()
        {
            _logger.LogInformation("ExecutePreviousPage called. CanNavigatePrevious: {CanNavigate}, IsPdfDocument: {IsPdf}, CurrentPage: {Current}, TotalPages: {Total}", 
                CanNavigatePrevious, IsPdfDocument, CurrentPage, TotalPages);
            
            if (CanNavigatePrevious)
            {
                var newPage = Math.Max(1, CurrentPage - 1);
                _logger.LogInformation("Navigating from page {OldPage} to page {NewPage}", CurrentPage, newPage);
                CurrentPage = newPage;
                OnPropertyChanged(nameof(CanNavigatePrevious));
                OnPropertyChanged(nameof(CanNavigateNext));
            }
            else
            {
                _logger.LogWarning("Cannot navigate to previous page. Current state - IsPdf: {IsPdf}, CurrentPage: {Current}, TotalPages: {Total}", 
                    IsPdfDocument, CurrentPage, TotalPages);
            }
        }

        private void ExecuteNextPage()
        {
            _logger.LogInformation("ExecuteNextPage called. CanNavigateNext: {CanNavigate}, IsPdfDocument: {IsPdf}, CurrentPage: {Current}, TotalPages: {Total}", 
                CanNavigateNext, IsPdfDocument, CurrentPage, TotalPages);
            
            if (CanNavigateNext)
            {
                var newPage = Math.Min(TotalPages, CurrentPage + 1);
                _logger.LogInformation("Navigating from page {OldPage} to page {NewPage}", CurrentPage, newPage);
                CurrentPage = newPage;
                OnPropertyChanged(nameof(CanNavigatePrevious));
                OnPropertyChanged(nameof(CanNavigateNext));
            }
            else
            {
                _logger.LogWarning("Cannot navigate to next page. Current state - IsPdf: {IsPdf}, CurrentPage: {Current}, TotalPages: {Total}", 
                    IsPdfDocument, CurrentPage, TotalPages);
            }
        }

        private void ExecuteZoomIn()
        {
            _logger.LogInformation("ExecuteZoomIn called. CanZoomIn: {CanZoom}, CurrentIndex: {Index}, ZoomLevel: {Level}%", 
                CanZoomIn, _currentZoomIndex, ZoomLevel * 100);
            
            if (CanZoomIn)
            {
                _currentZoomIndex++;
                ZoomLevel = _zoomLevels[_currentZoomIndex];
                _logger.LogInformation("Zoomed in to {ZoomLevel}% (index {Index})", ZoomLevel * 100, _currentZoomIndex);
                OnPropertyChanged(nameof(ZoomLevelText));
                OnPropertyChanged(nameof(CanZoomIn));
                OnPropertyChanged(nameof(CanZoomOut));
                
                // Trigger WebView refresh for PDF zoom
                if (IsPdfDocument) OnPropertyChanged(nameof(DocumentImage));
            }
            else
            {
                _logger.LogWarning("Cannot zoom in. Current index: {Index}, Max index: {Max}", 
                    _currentZoomIndex, _zoomLevels.Count - 1);
            }
        }

        private void ExecuteZoomOut()
        {
            if (CanZoomOut)
            {
                _currentZoomIndex--;
                ZoomLevel = _zoomLevels[_currentZoomIndex];
                _logger.LogDebug("Zoomed out to {ZoomLevel}%", ZoomLevel * 100);
                OnPropertyChanged(nameof(ZoomLevelText));
                OnPropertyChanged(nameof(CanZoomIn));
                OnPropertyChanged(nameof(CanZoomOut));
                
                // Trigger WebView refresh for PDF zoom
                if (IsPdfDocument) OnPropertyChanged(nameof(DocumentImage));
            }
        }

        private void ExecuteFitToWidth()
        {
            // Reset to 100% zoom
            _currentZoomIndex = 3; // 1.0 (100%)
            ZoomLevel = _zoomLevels[_currentZoomIndex];
            _logger.LogDebug("Fit to width: reset zoom to {ZoomLevel}%", ZoomLevel * 100);
            OnPropertyChanged(nameof(ZoomLevelText));
            OnPropertyChanged(nameof(CanZoomIn));
            OnPropertyChanged(nameof(CanZoomOut));
            
            // Trigger WebView refresh for PDF zoom
            if (IsPdfDocument) OnPropertyChanged(nameof(DocumentImage));
        }

        #endregion

        #region Document Loading

        /// <summary>
        /// Loads document from streaming URL using DocumentService with multi-format support
        /// </summary>
        public async Task LoadDocumentAsync()
        {
            try
            {
                IsLoading = true;
                LoadingMessage = "Loading document...";
                ErrorMessage = string.Empty;
                DocumentDataUrl = null;
                DocumentImage = null;
                
                _logger.LogInformation("Starting multi-format document load for job {JobId}", Job.JobId);
                
                // Get document from service (handles streaming URL retrieval and caching)
                var result = await _documentService.GetDocumentPreviewAsync(Job);
                
                if (!result.Success)
                {
                    _logger.LogError("Failed to load document for job {JobId}: {Error}", Job.JobId, result.ErrorMessage);
                    ErrorMessage = result.ErrorMessage;
                    return;
                }
                
                _logger.LogInformation("Document loaded successfully for job {JobId}: {Size} bytes, type: {ContentType}", 
                    Job.JobId, result.DocumentData.Length, result.ContentType);
                
                // Detect file type and process accordingly
                var fileType = _documentService.DetectFileType(result.ContentType, Job.OriginalFileName);
                _logger.LogInformation("Detected file type: {FileType} for job {JobId}", fileType, Job.JobId);
                
                await ProcessMultiFormatDocument(result.DocumentData, result.ContentType, fileType);
                
                IsLoading = false;
                LoadingMessage = "Document loaded successfully";
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Unexpected error loading document for job {JobId}", Job.JobId);
                ErrorMessage = $"Unexpected error: {ex.Message}";
                IsLoading = false;
            }
        }
        
        /// <summary>
        /// Processes multi-format documents based on detected file type
        /// </summary>
        private async Task ProcessMultiFormatDocument(byte[] documentData, string contentType, SupportedFileType fileType)
        {
            try
            {
                LoadingMessage = $"Processing {fileType} document...";
                
                switch (fileType)
                {
                    case SupportedFileType.PDF:
                        await ProcessPdfDocument(documentData);
                        break;
                        
                    case SupportedFileType.DOCX:
                        await ProcessDocxDocument(documentData);
                        break;
                        
                    case SupportedFileType.JPG:
                    case SupportedFileType.PNG:
                        await ProcessImageDocument(documentData, contentType);
                        break;
                        
                    default:
                        _logger.LogWarning("Unsupported file type: {FileType}, attempting to display as text", fileType);
                        ProcessTextDocument(documentData, "text/plain");
                        break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing {FileType} document", fileType);
                ErrorMessage = $"Cannot display {fileType} document: {ex.Message}";
            }
        }
        
        /// <summary>
        /// Processes DOCX documents by converting to HTML
        /// </summary>
        private async Task ProcessDocxDocument(byte[] docxData)
        {
            try
            {
                _logger.LogInformation("Processing DOCX document: {Size} bytes", docxData.Length);
                
                // Convert DOCX to HTML using DocumentService
                var htmlResult = await _documentService.ConvertDocxToHtmlAsync(docxData, Job.JobId);
                
                if (!htmlResult.Success)
                {
                    _logger.LogError("Failed to convert DOCX to HTML: {Error}", htmlResult.ErrorMessage);
                    ErrorMessage = $"Failed to convert DOCX: {htmlResult.ErrorMessage}";
                    return;
                }
                
                // Set properties for non-PDF document
                IsPdfDocument = false;
                TotalPages = 1;
                CurrentPage = 1;
                
                // Create data URL for HTML content
                var base64 = Convert.ToBase64String(htmlResult.DocumentData);
                DocumentDataUrl = $"data:text/html;base64,{base64}";
                
                _logger.LogInformation("Successfully processed DOCX document as HTML");
                
                // Update UI properties
                OnPropertyChanged(nameof(CanNavigatePrevious));
                OnPropertyChanged(nameof(CanNavigateNext));
                OnPropertyChanged(nameof(CanNavigatePages));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing DOCX document");
                ErrorMessage = $"Failed to process DOCX document: {ex.Message}";
            }
        }
        
        /// <summary>
        /// Processes image documents by wrapping in HTML
        /// </summary>
        private async Task ProcessImageDocument(byte[] imageData, string contentType)
        {
            try
            {
                _logger.LogInformation("Processing image document: {Size} bytes, type: {ContentType}", imageData.Length, contentType);
                
                // Wrap image in HTML using DocumentService
                var htmlResult = await _documentService.PrepareImageForDisplayAsync(imageData, contentType, Job.JobId, Job.OriginalFileName);
                
                if (!htmlResult.Success)
                {
                    _logger.LogError("Failed to prepare image for display: {Error}", htmlResult.ErrorMessage);
                    ErrorMessage = $"Failed to display image: {htmlResult.ErrorMessage}";
                    return;
                }
                
                // Set properties for image document
                IsPdfDocument = false;
                TotalPages = 1;
                CurrentPage = 1;
                
                // Create data URL for HTML content
                var base64 = Convert.ToBase64String(htmlResult.DocumentData);
                DocumentDataUrl = $"data:text/html;base64,{base64}";
                
                _logger.LogInformation("Successfully processed image document as HTML");
                
                // Update UI properties
                OnPropertyChanged(nameof(CanNavigatePrevious));
                OnPropertyChanged(nameof(CanNavigateNext));
                OnPropertyChanged(nameof(CanNavigatePages));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing image document");
                ErrorMessage = $"Failed to process image document: {ex.Message}";
            }
        }
        
        
        /// <summary>
        /// Processes PDF document using PdfiumViewer
        /// </summary>
        private async Task ProcessPdfDocument(byte[] pdfData)
        {
            try
            {
                _logger.LogInformation("Processing PDF document: {Size} bytes", pdfData.Length);
                
                // Load PDF into the renderer
                var loadResult = _pdfRenderer.LoadPdfDocument(pdfData);
                if (!loadResult.Success)
                {
                    _logger.LogError("Failed to load PDF: {Error}", loadResult.ErrorMessage);
                    ErrorMessage = $"Failed to load PDF: {loadResult.ErrorMessage}";
                    return;
                }
                
                // Update document properties
                IsPdfDocument = true;
                TotalPages = loadResult.PageCount;
                CurrentPage = 1;
                
                // Notify UI about PDF-specific property changes
                OnPropertyChanged(nameof(CanNavigatePrevious));
                OnPropertyChanged(nameof(CanNavigateNext));
                OnPropertyChanged(nameof(CanNavigatePages));
                OnPropertyChanged(nameof(CanZoomIn));
                OnPropertyChanged(nameof(CanZoomOut));
                OnPropertyChanged(nameof(ZoomLevelText));
                
                _logger.LogInformation("PDF properties set - IsPdf: {IsPdf}, TotalPages: {Total}, CanNavigateNext: {CanNext}, CanNavigatePrevious: {CanPrev}", 
                    IsPdfDocument, TotalPages, CanNavigateNext, CanNavigatePrevious);
                
                // Render all pages at medium quality for preview
                _logger.LogInformation("Rendering {PageCount} PDF pages at 150 DPI", TotalPages);
                await Task.Run(() => 
                {
                    _pdfPages = _pdfRenderer.RenderAllPages(150);
                });
                
                if (_pdfPages != null && _pdfPages.Length > 0)
                {
                    // Set the first page as the current document image
                    DocumentImage = _pdfPages[0];
                    _logger.LogInformation("Successfully processed PDF document: {PageCount} pages rendered", _pdfPages.Length);
                }
                else
                {
                    ErrorMessage = "Failed to render PDF pages";
                    _logger.LogError("PDF pages array is null or empty after rendering");
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing PDF document");
                ErrorMessage = $"Failed to process PDF: {ex.Message}";
            }
        }
        
        /// <summary>
        /// Processes text documents (HTML, plain text)
        /// </summary>
        private void ProcessTextDocument(byte[] textData, string contentType)
        {
            try
            {
                var text = Encoding.UTF8.GetString(textData);
                
                if (contentType.Contains("html"))
                {
                    // Create data URL for HTML content
                    var base64 = Convert.ToBase64String(textData);
                    DocumentDataUrl = $"data:text/html;base64,{base64}";
                }
                else
                {
                    // Wrap plain text in HTML for WebView2 display
                    var htmlContent = $@"
                    <!DOCTYPE html>
                    <html>
                    <head>
                        <meta charset='utf-8'>
                        <title>Text Document</title>
                        <style>
                            body {{ font-family: 'Consolas', monospace; padding: 20px; line-height: 1.4; }}
                            pre {{ white-space: pre-wrap; word-wrap: break-word; }}
                        </style>
                    </head>
                    <body>
                        <pre>{System.Web.HttpUtility.HtmlEncode(text)}</pre>
                    </body>
                    </html>";
                    
                    var htmlBytes = Encoding.UTF8.GetBytes(htmlContent);
                    var base64 = Convert.ToBase64String(htmlBytes);
                    DocumentDataUrl = $"data:text/html;base64,{base64}";
                }
                
                TotalPages = 1;
                CurrentPage = 1;
                
                _logger.LogInformation("Text document processed: {Size} bytes", textData.Length);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error processing text document");
                throw new InvalidOperationException("Failed to process text document", ex);
            }
        }
        
        
        /// <summary>
        /// Updates the displayed page when PDF page navigation occurs
        /// </summary>
        private void UpdateCurrentPdfPage()
        {
            if (IsPdfDocument && _pdfPages != null && CurrentPage >= 1 && CurrentPage <= _pdfPages.Length)
            {
                var pageIndex = CurrentPage - 1; // Convert to zero-based index
                DocumentImage = _pdfPages[pageIndex];
                _logger.LogDebug("Updated PDF display to page {CurrentPage}", CurrentPage);
                
                // Notify that document has changed for WebView refresh
                OnPropertyChanged(nameof(DocumentImage));
            }
        }
        
        #endregion
        
        /// <summary>
        /// Loads available printers from the system
        /// </summary>
        private async Task LoadAvailablePrintersAsync()
        {
            try
            {
                _logger.LogInformation("Loading available printers for job {JobId}", Job.JobId);
                
                // Get printer discovery service
                var printerService = ServiceProvider.GetPrinterDiscoveryService();
                
                // Discover available printers
                var discoveryResult = await printerService.DiscoverPrintersAsync();
                if (!discoveryResult.Success)
                {
                    throw new InvalidOperationException($"Printer discovery failed: {discoveryResult.Message}");
                }
                
                var localPrinters = discoveryResult.Printers;
                
                // Convert to SimplePrinter models with basic compatibility checking
                var simplePrinters = new List<SimplePrinter>();
                foreach (var localPrinter in localPrinters)
                {
                    var simplePrinter = SimplePrinter.FromLocalPrinter(localPrinter, Job.PrintSpecs);
                    simplePrinters.Add(simplePrinter);
                    
                    _logger.LogDebug("Discovered printer: {PrinterName}, Online: {IsOnline}, Compatible: {IsCompatible}", 
                        simplePrinter.PrinterName, simplePrinter.IsOnline, simplePrinter.IsCompatible);
                }
                
                // Update UI on the main thread
                System.Windows.Application.Current.Dispatcher.Invoke(() =>
                {
                    AvailablePrinters.Clear();
                    foreach (var printer in simplePrinters)
                    {
                        AvailablePrinters.Add(printer);
                    }
                    
                    // Auto-select the first compatible and online printer, preferring default
                    var defaultPrinter = AvailablePrinters.FirstOrDefault(p => p.IsDefault && p.IsOnline && p.IsCompatible);
                    var firstCompatible = AvailablePrinters.FirstOrDefault(p => p.IsOnline && p.IsCompatible);
                    
                    SelectedPrinter = defaultPrinter ?? firstCompatible;
                    
                    if (SelectedPrinter != null)
                    {
                        _logger.LogInformation("Auto-selected printer: {PrinterName}", SelectedPrinter.PrinterName);
                    }
                    else
                    {
                        _logger.LogWarning("No compatible online printers found");
                    }
                });
                
                _logger.LogInformation("Loaded {Count} printers, {OnlineCount} online, {CompatibleCount} compatible", 
                    simplePrinters.Count, 
                    simplePrinters.Count(p => p.IsOnline),
                    simplePrinters.Count(p => p.IsCompatible));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error loading available printers");
                
                // Add a dummy "No printers found" entry
                System.Windows.Application.Current.Dispatcher.Invoke(() =>
                {
                    AvailablePrinters.Clear();
                    AvailablePrinters.Add(new SimplePrinter
                    {
                        PrinterName = "none",
                        DisplayName = "No printers available",
                        IsOnline = false,
                        IsCompatible = false,
                        CompatibilityReason = "Failed to discover printers"
                    });
                });
            }
        }
        
        #region Simple Job Management
        /// <summary>
        /// Closes the document preview window
        /// </summary>
        private async Task CloseWindowAsync()
        {
            try
            {
                // Give UI time to show success message
                await Task.Delay(2000);
                
                // Find and close the window
                var window = System.Windows.Application.Current.Windows.OfType<Views.DocumentPreviewWindow>()
                    .FirstOrDefault(w => w.DataContext == this);
                
                if (window != null)
                {
                    window.Dispatcher.Invoke(() => window.Close());
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error closing document preview window");
            }
        }

        #endregion

        #region WebView Integration Methods

        public void OnDocumentLoaded(bool success)
        {
            // TODO: Handle document loaded event
        }

        public void OnDOMContentLoaded()
        {
            // TODO: Handle DOM content loaded event
        }

        #endregion

        #region INotifyPropertyChanged Implementation

        public event PropertyChangedEventHandler? PropertyChanged;

        protected virtual void OnPropertyChanged([System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        }

        protected bool SetProperty<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value))
                return false;

            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }

        #endregion

        #region IDisposable Implementation

        private bool _disposed = false;

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                if (disposing)
                {
                    // Clean up managed resources
                }
                _disposed = true;
            }
        }

        #endregion
    }


    /// <summary>
    /// Simple relay command implementation for commands
    /// </summary>
    public class RelayCommand : ICommand
    {
        private readonly Action _execute;
        private readonly Func<bool>? _canExecute;

        public RelayCommand(Action execute, Func<bool>? canExecute = null)
        {
            _execute = execute ?? throw new ArgumentNullException(nameof(execute));
            _canExecute = canExecute;
        }

        public event EventHandler? CanExecuteChanged
        {
            add { CommandManager.RequerySuggested += value; }
            remove { CommandManager.RequerySuggested -= value; }
        }

        public bool CanExecute(object? parameter)
        {
            return _canExecute?.Invoke() ?? true;
        }

        public void Execute(object? parameter)
        {
            _execute();
        }
    }
}