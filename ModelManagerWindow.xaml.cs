using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;

namespace LiveCaption;

/// <summary>모델 내려받기·삭제·선택 창.</summary>
public partial class ModelManagerWindow : Window
{
    #region 필드 및 초기화
    public string? SelectedModelPath { get; private set; }
    private CancellationTokenSource? download;
    private bool closeAfterDownload;

    public ModelManagerWindow(string? selected)
    {
        InitializeComponent();
        SelectedModelPath = selected;
        RefreshRows();
    }

    #endregion

    #region 목록 표시
    /// <summary>모델 목록 UI를 상태(선택/설치/미설치)에 맞게 다시 그린다.</summary>
    private void RefreshRows()
    {
        Rows.Children.Clear();
        foreach (var model in ModelStore.Models)
        {
            var installed = ModelStore.IsInstalled(model);
            var selected = installed && string.Equals(SelectedModelPath, ModelStore.GetPath(model), StringComparison.OrdinalIgnoreCase);
            var grid = new Grid { Margin = new Thickness(0, 12, 0, 12) };
            foreach (var width in new[] { new GridLength(1, GridUnitType.Star), new GridLength(90), new GridLength(105), new GridLength(205) })
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var name = new TextBlock { Text = model.Id + (model.Id == "large-v3-turbo-q5_0" ? " ★" : ""), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            grid.Children.Add(name);
            var size = new TextBlock { Text = model.Size, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(size, 1); grid.Children.Add(size);
            var status = new TextBlock { Text = selected ? "선택됨" : installed ? "설치됨" : File.Exists(ModelStore.GetPath(model)) ? "다시 받기 필요" : "받지 않음", VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            status.SetResourceReference(TextBlock.ForegroundProperty, selected ? "AccentBrush" : "MutedBrush");
            Grid.SetColumn(status, 2); grid.Children.Add(status);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
            var use = new Button { Content = installed ? "사용" : "내려받기", IsEnabled = download == null && !selected, Padding = new Thickness(14, 6, 14, 6), Style = (Style)FindResource("PrimaryButton") };
            use.Click += async (_, _) =>
            {
                if (installed) { SelectedModelPath = ModelStore.GetPath(model); RefreshRows(); }
                else await Download(model);
            };
            use.Opacity = use.IsEnabled ? 1 : 0.45; // 공용 버튼 스타일에는 비활성 표시가 없다
            actions.Children.Add(use);
            if (File.Exists(ModelStore.GetPath(model)))
            {
                var delete = new Button { Content = "삭제", IsEnabled = download == null, Padding = new Thickness(14, 6, 14, 6), Margin = new Thickness(6, 0, 0, 0), Style = (Style)FindResource("GhostButton") };
                delete.Click += (_, _) => Delete(model);
                delete.Opacity = delete.IsEnabled ? 1 : 0.45;
                actions.Children.Add(delete);
            }
            Grid.SetColumn(actions, 3); grid.Children.Add(actions);
            var description = new TextBlock { Text = model.Description, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0), FontSize = 12 };
            description.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            Grid.SetRow(description, 1); Grid.SetColumnSpan(description, 4); grid.Children.Add(description);
            Rows.Children.Add(grid);
        }
        SelectedLabel.Text = SelectedModelPath == null ? "모델을 내려받거나 기존 GGML 파일을 선택하세요." : $"선택한 모델: {Path.GetFileName(SelectedModelPath)}";
        SelectedLabel.ToolTip = SelectedModelPath;
        LocalButton.IsEnabled = download == null;
        CancelButton.IsEnabled = download != null;
        LocalButton.Opacity = LocalButton.IsEnabled ? 1 : 0.45; CancelButton.Opacity = CancelButton.IsEnabled ? 1 : 0.45;
    }

    #endregion

    #region 다운로드/삭제/로컬 선택
    private async Task Download(ModelInfo model)
    {
        download = new CancellationTokenSource();
        RefreshRows();
        DownloadProgress.Visibility = Visibility.Visible;
        DownloadProgress.Value = 0;
        DownloadStatus.Text = $"{model.Id} 연결 중…";
        try
        {
            var progress = new Progress<double>(value =>
            {
                DownloadProgress.Value = value;
                DownloadStatus.Text = $"{model.Id} · {value:F1}% · {model.Size}";
            });
            await ModelStore.DownloadAsync(model, progress, download.Token);
            SelectedModelPath = ModelStore.GetPath(model);
            DownloadStatus.Text = "다운로드와 SHA-256 검증 완료 · 사용할 모델로 선택했습니다.";
        }
        catch (OperationCanceledException) { DownloadStatus.Text = "다운로드를 취소했습니다."; }
        catch (Exception ex) { DownloadStatus.Text = $"다운로드 실패: {ex.Message}"; }
        finally
        {
            download.Dispose(); download = null;
            DownloadProgress.Visibility = Visibility.Collapsed;
            RefreshRows();
            if (closeAfterDownload) Close();
        }
    }

    private void Delete(ModelInfo model)
    {
        if (MessageBox.Show(this, $"{model.Id} 모델 파일을 삭제할까요?", "모델 삭제", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            var path = ModelStore.GetPath(model);
            File.Delete(path);
            if (string.Equals(SelectedModelPath, path, StringComparison.OrdinalIgnoreCase)) SelectedModelPath = null;
            DownloadStatus.Text = $"{model.Id} 모델을 삭제했습니다.";
            RefreshRows();
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "삭제 실패"); }
    }

    private void ChooseLocal(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog { Filter = "Whisper GGML (*.bin)|*.bin" };
        if (dialog.ShowDialog(this) == true) { SelectedModelPath = dialog.FileName; RefreshRows(); }
    }
    #endregion

    #region 창 이벤트
    private void CancelDownload(object sender, RoutedEventArgs e) => download?.Cancel();
    private void CloseWindow(object sender, RoutedEventArgs e) => Close();
    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (download == null) return;
        e.Cancel = true; closeAfterDownload = true; download.Cancel();
        DownloadStatus.Text = "다운로드를 취소하고 닫는 중…";
    }
    #endregion
}
