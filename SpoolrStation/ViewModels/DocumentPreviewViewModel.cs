using SpoolrStation.Models;
using SpoolrStation.Services;
using SpoolrStation.Services.Core;
using SpoolrStation.Services.Interfaces;
using SpoolrStation.Utilities;
using System.ComponentModel;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;

namespace SpoolrStation.ViewModels
{
    public class DocumentPreviewViewModel : BaseViewModel, IDisposable
    {
        private readonly IDocumentService _documentService;
        private readonly AuthenticationStateManager _authStateManager;
        private DocumentPrintJob _job;
        private string? _documentSource;
        private bool _isLoading;
        private string _errorMessage = string.Empty;
        private bool _isPdfDocument;
        private BitmapImage? _documentImage; // FIX: Changed from BitmapSource to BitmapImage
        private int _currentPage;
        private int _totalPages;
        private double _zoomLevel = 1.0;

        public DocumentPrintJob Job { get => _job; set => SetProperty(ref _job, value); }
        public string? DocumentSource { get => _documentSource; set => SetProperty(ref _documentSource, value); }
        public bool IsLoading { get => _isLoading; set => SetProperty(ref _isLoading, value); }
        public string ErrorMessage { get => _errorMessage; set => SetProperty(ref _errorMessage, value); }
        public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

        public bool IsPdfDocument { get => _isPdfDocument; set => SetProperty(ref _isPdfDocument, value); }
        public BitmapImage? DocumentImage { get => _documentImage; set => SetProperty(ref _documentImage, value); } // FIX: Changed from BitmapSource to BitmapImage
        public int CurrentPage { get => _currentPage; set => SetProperty(ref _currentPage, value); }
        public int TotalPages { get => _totalPages; set => SetProperty(ref _totalPages, value); }
        public double ZoomLevel { get => _zoomLevel; set => SetProperty(ref _zoomLevel, value); }
        public string DocumentDataUrl => DocumentSource ?? string.Empty;

        public ICommand PrintCommand { get; }
        public ICommand CloseCommand { get; }
        public ICommand RejectJobCommand { get; }
        public ICommand RefreshPreviewCommand { get; }
        public ICommand NextPageCommand { get; }
        public ICommand PreviousPageCommand { get; }
        public ICommand ZoomInCommand { get; }
        public ICommand ZoomOutCommand { get; }
        public ICommand FitToWidthCommand { get; }

        public DocumentPreviewViewModel(DocumentPrintJob job, IDocumentService? documentService = null)
        {
            _job = job;
            _documentService = documentService ?? Services.ServiceProvider.GetDocumentService();
            _authStateManager = Services.ServiceProvider.GetAuthenticationStateManager();

            PrintCommand = new RelayCommand(async () => await ExecutePrint(), () => !IsLoading);
            // FIX: Fully qualify System.Windows.Application to resolve ambiguity
            CloseCommand = new RelayCommand(() => System.Windows.Application.Current.Windows.OfType<Window>().SingleOrDefault(w => w.DataContext == this)?.Close());
            RejectJobCommand = new RelayCommand(() => { /* Placeholder */ });
            RefreshPreviewCommand = new RelayCommand(async () => await LoadDocumentAsync());
            NextPageCommand = new RelayCommand(() => { if (CurrentPage < TotalPages) CurrentPage++; });
            PreviousPageCommand = new RelayCommand(() => { if (CurrentPage > 1) CurrentPage--; });
            ZoomInCommand = new RelayCommand(() => { ZoomLevel *= 1.2; });
            ZoomOutCommand = new RelayCommand(() => { ZoomLevel /= 1.2; });
            FitToWidthCommand = new RelayCommand(() => { /* Placeholder */ });

            _ = LoadDocumentAsync();
        }

        // FIX: Add boolean parameter to match the call from the View's code-behind
        public void OnDocumentLoaded(bool isSuccess) 
        {
            // Placeholder for any logic needed after the document loads in the view
        }
        public void OnDOMContentLoaded() { /* Placeholder */ }

        private async Task LoadDocumentAsync()
        {
            IsLoading = true;
            ErrorMessage = string.Empty;
            OnPropertyChanged(nameof(HasError));

            try
            {
                var authToken = await _authStateManager.GetValidTokenAsync();
                if (string.IsNullOrEmpty(authToken))
                {
                    throw new InvalidOperationException("Authentication required - please log in.");
                }

                var result = await _documentService.GetDocumentPreviewAsync(Job, authToken);

                if (result.Success)
                {
                    var fileType = _documentService.DetectFileType(result.ContentType, Job.OriginalFileName);
                    IsPdfDocument = fileType == SupportedFileType.PDF;

                    string tempFilePath = Path.Combine(Path.GetTempPath(), $"spoolr_preview_{Guid.NewGuid()}");

                    switch (fileType)
                    {
                        case SupportedFileType.DOCX:
                            var htmlResult = await _documentService.ConvertDocxToHtmlAsync(result.Data, Job.JobId);
                            if (htmlResult.Success) { tempFilePath = Path.ChangeExtension(tempFilePath, ".html"); await File.WriteAllBytesAsync(tempFilePath, htmlResult.Data); } else { throw new Exception(htmlResult.ErrorMessage); }
                            break;
                        case SupportedFileType.JPG:
                        case SupportedFileType.PNG:
                            var imageHtmlResult = await _documentService.PrepareImageForDisplayAsync(result.Data, result.ContentType, Job.JobId, Job.OriginalFileName);
                            if (imageHtmlResult.Success) { tempFilePath = Path.ChangeExtension(tempFilePath, ".html"); await File.WriteAllBytesAsync(tempFilePath, imageHtmlResult.Data); } else { throw new Exception(imageHtmlResult.ErrorMessage); }
                            break;
                        default:
                            tempFilePath = Path.ChangeExtension(tempFilePath, ".pdf");
                            await File.WriteAllBytesAsync(tempFilePath, result.Data);
                            break;
                    }
                    DocumentSource = tempFilePath;
                }
                else
                {
                    throw new Exception(result.ErrorMessage);
                }
            }
            catch (Exception ex)
            {
                ErrorMessage = $"Failed to load document: {ex.Message}";
                OnPropertyChanged(nameof(HasError));
            }
            finally
            {
                IsLoading = false;
            }
        }

        private async Task ExecutePrint()
        {
            // FIX: Fully qualify System.Windows.MessageBox to resolve ambiguity
            System.Windows.MessageBox.Show("Printing functionality to be implemented.");
            await Task.CompletedTask;
        }

        public void Dispose()
        {
            if (!string.IsNullOrEmpty(DocumentSource) && File.Exists(DocumentSource))
            {
                try { File.Delete(DocumentSource); } catch { /* Ignore */ }
            }
        }
    }
}
