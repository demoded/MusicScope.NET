using System;
using System.IO;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using MusicScope.Desktop.ViewModels;

namespace MusicScope.Desktop.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    protected override void OnClosed(EventArgs e)
    {
        if (DataContext is IDisposable disposable)
        {
            disposable.Dispose();
        }
        base.OnClosed(e);
    }

    private async void OnOpenFileClick(object? sender, RoutedEventArgs e)
    {
        string? localPath = await PickAudioFileAsync("Open Audio File");
        if (localPath != null && DataContext is MainViewModel vm)
        {
            await vm.LoadFileCommand.ExecuteAsync(localPath);
        }
    }

    private async void OnPlayPauseClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
            return;

        if (vm.IsPlaybackActive)
        {
            await vm.TogglePlayPauseCommand.ExecuteAsync(null);
            return;
        }

        if (!string.IsNullOrWhiteSpace(vm.FilePath) && File.Exists(vm.FilePath))
        {
            await vm.PlayFileCommand.ExecuteAsync(vm.FilePath);
            return;
        }

        string? selectedPath = await PickAudioFileAsync("Open Audio File for Real-Time Playback");
        if (selectedPath != null)
        {
            await vm.PlayFileCommand.ExecuteAsync(selectedPath);
        }
    }

    private async void OnStopPlaybackClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
        {
            await vm.StopPlaybackCommand.ExecuteAsync(null);
        }
    }

    private async void OnStartMeasurementClick(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm && !string.IsNullOrWhiteSpace(vm.FilePath) && File.Exists(vm.FilePath))
        {
            await vm.AnalyzeFileCommand.ExecuteAsync(vm.FilePath);
            return;
        }

        await OpenAndAnalyzeFileAsync();
    }

    private async Task OpenAndAnalyzeFileAsync()
    {
        string? localPath = await PickAudioFileAsync("Open Audio File for Analysis");
        if (localPath != null && DataContext is MainViewModel vm)
        {
            await vm.AnalyzeFileCommand.ExecuteAsync(localPath);
        }
    }

    private async Task<string?> PickAudioFileAsync(string title)
    {
        var topLevel = GetTopLevel(this);
        if (topLevel == null) return null;

        var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("Audio Files")
                {
                    Patterns = ["*.wav", "*.flac", "*.alac", "*.m4a", "*.mp3", "*.aac", "*.aiff", "*.aif", "*.dsf", "*.dff", "*.ogg", "*.opus", "*.wma"]
                },
                new FilePickerFileType("All Files") { Patterns = ["*.*"] }
            ]
        });

        return files.Count > 0 ? files[0].Path.LocalPath : null;
    }

    private async void OnExportReportClick(object? sender, RoutedEventArgs e)
    {
        var topLevel = GetTopLevel(this);
        if (topLevel == null || DataContext is not MainViewModel vm || vm.CurrentReport == null)
            return;

        var file = await topLevel.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Export Audio Analysis Report",
            DefaultExtension = "txt",
            SuggestedFileName = $"{vm.TrackTitle}_report",
            FileTypeChoices =
            [
                new FilePickerFileType("Text Report (.txt)") { Patterns = ["*.txt"] },
                new FilePickerFileType("CSV Spreadsheet (.csv)") { Patterns = ["*.csv"] },
                new FilePickerFileType("JSON Metadata (.json)") { Patterns = ["*.json"] }
            ]
        });

        if (file != null)
        {
            string targetPath = file.Path.LocalPath;
            await vm.ExportReportCommand.ExecuteAsync(targetPath);
        }
    }
}