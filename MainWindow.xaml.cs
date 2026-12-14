using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
namespace LiveCaption;
/// <summary>메인 창: 영상 재생, 인식 제어, 자막 표시/저장.</summary>
public partial class MainWindow : Window
{
    #region 필드
    private string? modelPath;
    private CancellationTokenSource? cancellation;
    private Task? recognition;
    private readonly List<CaptionItem> items = new();
    private Window? overlay;
    private TextBlock? overlayText;
    private int translatedShown = -1; // 큰 자막에 마지막으로 번역을 보여준 항목 번호
    private string translateError = ""; // 상태줄이 갱신돼도 남도록 따로 보관
    private ITranslator? translator; // 한국어 번역기(없으면 null)
    private bool closing; // 인식 종료를 기다린 뒤 창을 닫기 위한 플래그
    #endregion

    #region 초기화 및 모델 선택
    public MainWindow()
    {
        InitializeComponent();
        modelPath = ModelStore.LoadSelection();
        // 지난번 선택 복원 (번호가 범위를 벗어나면 XAML 기본값 유지)
        if (UiSettings.Load() is { } ui)
        {
            if (ui.Source >= 0 && ui.Source < Source.Items.Count) Source.SelectedIndex = ui.Source;
            if (ui.Language >= 0 && ui.Language < RecognitionLanguage.Items.Count) RecognitionLanguage.SelectedIndex = ui.Language;
            if (ui.Translation >= 0 && ui.Translation < TranslationMode.Items.Count) TranslationMode.SelectedIndex = ui.Translation;
        }
        ShowSelectedModel();
    }
    private void ShowSelectedModel() => Status.Text = modelPath == null ? "모델 관리에서 Turbo 모델을 받거나 기존 모델을 선택하세요." : $"선택한 모델: {Path.GetFileName(modelPath)} · 인식 시작 후 GPU/CPU 사용 상태가 표시됩니다.";
    #endregion

    #region 영상
    // 일반 YouTube 페이지를 열어 로그인 및 라이브 시청을 지원한다.
    private void OpenVideo(object sender, RoutedEventArgs e)
    {
        if (Uri.TryCreate(Url.Text.Trim(), UriKind.Absolute, out var uri) && uri.Scheme == "https" && (uri.Host == "youtu.be" || uri.Host == "youtube.com" || uri.Host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase))) Player.Source = uri;
        else MessageBox.Show("HTTPS 유튜브 주소를 입력하세요.");
    }
    #endregion

    #region 모델 선택
    /// <summary>모델 관리 창을 열고 선택 결과를 저장한다.</summary>
    private void ChooseModel(object sender, RoutedEventArgs e)
    {
        var dialog = new ModelManagerWindow(modelPath) { Owner = this };
        dialog.ShowDialog();
        modelPath = dialog.SelectedModelPath;
        ShowSelectedModel();
        try { ModelStore.SaveSelection(modelPath); }
        catch (Exception ex) { MessageBox.Show(this, $"모델은 선택했지만 다음 실행을 위한 저장에 실패했습니다.\n{ex.Message}", "설정 저장 실패"); }
    }
    #endregion

    #region 인식 시작/중지
    // UI 스레드에서는 상태만 갱신하고 모델 로딩과 추론은 작업 스레드에서 수행한다.
    private async void Start(object sender, RoutedEventArgs e)
    {
        if (recognition != null) return;
        if (modelPath == null) { ChooseModel(sender, e); if (modelPath == null) return; }
        var path = modelPath; var mic = Source.SelectedIndex == 1;
        var language = ((ComboBoxItem)RecognitionLanguage.SelectedItem).Content.ToString()!;
        SaveChoices();
        translator?.Dispose(); translator = null; translatedShown = -1; translateError = "";
        StartButton.IsEnabled = false; // 번역 모델 준비 중 중복 시작 방지
        try { translator = await CreateTranslatorAsync(); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "번역 설정"); StartButton.IsEnabled = true; Status.Text = ex.Message; return; }
        items.Clear(); History.Items.Clear(); RefreshTranscript(); Caption.Text = "모델 로딩 중...";
        cancellation = new CancellationTokenSource(); var token = cancellation.Token;
        StartButton.IsEnabled = ModelButton.IsEnabled = Source.IsEnabled = RecognitionLanguage.IsEnabled = TranslationMode.IsEnabled = false; StopButton.IsEnabled = true;
        // 콜백은 작업 스레드에서 호출되므로 UI 갱신은 Dispatcher로 넘긴다.
        recognition = Task.Run(() => Recognition.RunAsync(path, mic, language,
            item => Dispatcher.InvokeAsync(() => AddCaption(item, language == "auto")).Task,
            message => Dispatcher.InvokeAsync(() => Status.Text = message + translateError).Task, token));
        try { await recognition; } catch (OperationCanceledException) { } catch (Exception ex) { Status.Text = ex.Message; MessageBox.Show(ex.Message, "음성 인식 오류"); }
        finally { recognition = null; cancellation.Dispose(); cancellation = null; StartButton.IsEnabled = ModelButton.IsEnabled = Source.IsEnabled = RecognitionLanguage.IsEnabled = TranslationMode.IsEnabled = true; StopButton.IsEnabled = false; Caption.Text = "인식 종료"; if (overlayText != null) overlayText.Text = ""; }
    }
    private void SaveChoices() => new UiSettings(Source.SelectedIndex, RecognitionLanguage.SelectedIndex, TranslationMode.SelectedIndex).Save();

    private void Stop(object sender, RoutedEventArgs e) { cancellation?.Cancel(); StopButton.IsEnabled = false; }
    #endregion

    #region 자막 표시 및 번역
    private static string Show(CaptionItem x) => x.Translation.Length > 0 ? x.Text + "\n" + x.Translation : x.Text;
    private void SetCaption(string text) { Caption.Text = text; if (overlayText != null) overlayText.Text = text; }
    private static string HistoryLine(CaptionItem x, bool auto) => $"{x.Start:hh\\:mm\\:ss}  {(auto ? $"[{x.Language}] " : "")}{x.Text}" + (x.Translation.Length > 0 ? "  →  " + x.Translation : "");

    /// <summary>선택한 번역 방식에 맞는 번역기를 만든다. 설정이 부족하면 예외 메시지로 안내하고, 오프라인 모델이 없으면 내려받는다.</summary>
    private async Task<ITranslator?> CreateTranslatorAsync()
    {
        switch (TranslationMode.SelectedIndex)
        {
            case 1:
                return DeepLKey.Load() is { } key ? new DeepLTranslator(key)
                    : throw new InvalidOperationException("DeepL API 키가 없습니다. 'DeepL 키' 버튼으로 입력하세요.");
            case 2:
                if (!OfflineTranslator.IsInstalled())
                {
                    if (MessageBox.Show(this, "오프라인 번역 모델(약 900MB)을 내려받을까요? 모델은 실행 파일 옆 MODEL 폴더에 저장됩니다.", "번역 모델", MessageBoxButton.YesNo) != MessageBoxResult.Yes)
                        throw new OperationCanceledException("오프라인 번역 모델이 없어 시작하지 않았습니다.");
                    await OfflineTranslator.DownloadAsync(new Progress<double>(p => Status.Text = $"번역 모델 내려받는 중 {p:F1}%"), default);
                }
                Status.Text = "번역 모델 로딩 중...";
                return await Task.Run(() => (ITranslator)new OfflineTranslator());
            default:
                return null;
        }
    }

    /// <summary>DeepL 키 입력 창. 입력값은 화면에 표시하지 않고 DPAPI로 암호화해 저장한다. 비워서 저장하면 삭제한다.</summary>
    private void SetDeepLKey(object sender, RoutedEventArgs e)
    {
        var box = new PasswordBox { Margin = new Thickness(0, 8, 0, 12) };
        var ok = new Button { Content = "저장", IsDefault = true, Padding = new Thickness(16, 4, 16, 4) };
        var dialog = new Window
        {
            Title = "DeepL API 키", Width = 420, SizeToContent = SizeToContent.Height, Owner = this, ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel { Margin = new Thickness(14), Children = { new TextBlock { Text = DeepLKey.Load() == null ? "키를 붙여넣으세요." : "키가 설정되어 있습니다. 새 키를 입력하면 바꾸고, 비워서 저장하면 삭제합니다." , TextWrapping = TextWrapping.Wrap }, box, ok } }
        };
        ok.Click += (_, _) =>
        {
            try { DeepLKey.Save(box.Password.Trim()); dialog.DialogResult = true; }
            catch (Exception ex) { MessageBox.Show(dialog, ex.Message, "키 저장 실패"); }
        };
        dialog.ShowDialog();
    }

    /// <summary>원문을 먼저 보여주고, 한국어가 아니면 번역이 끝나는 대로 같은 항목을 갱신한다.</summary>
    private void AddCaption(CaptionItem item, bool auto)
    {
        items.Add(item); var index = items.Count - 1;
        SetCaption(Show(item));
        History.Items.Add(HistoryLine(item, auto)); History.ScrollIntoView(History.Items[index]); RefreshTranscript();
        if (translator is not { } tr || item.Language == "ko") return;
        var token = cancellation?.Token ?? default;
        _ = Task.Run(async () =>
        {
            try
            {
                var korean = await tr.ToKoreanAsync(item.Text, item.Language, token);
                await Dispatcher.InvokeAsync(() =>
                {
                    // 새 인식을 시작해 목록이 바뀌었으면 버린다.
                    if (index >= items.Count || items[index] != item) return;
                    var done = item with { Translation = korean }; items[index] = done;
                    History.Items[index] = HistoryLine(done, auto); RefreshTranscript();
                    // 번역은 다음 자막이 나온 뒤에 끝나는 경우가 많아, 더 새로운 번역이면 큰 자막에도 보여준다.
                    if (index > translatedShown) { translatedShown = index; SetCaption(Show(done)); }
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { await Dispatcher.InvokeAsync(() => { translateError = " · 번역 실패: " + ex.Message; Status.Text += translateError; }); }
        });
    }
    #endregion

    #region 기록 전체 보기 (팝업)
    private Window? transcript;
    private TextBox? transcriptBox;

    private static string Entry(CaptionItem x) =>
        $"{x.Start:hh\\:mm\\:ss}  {(x.Language.Length > 0 ? $"[{x.Language}] " : "")}{x.Text}" + (x.Translation.Length > 0 ? "\r\n    → " + x.Translation : ""); // TextBox는 줄바꿈을 \r\n으로 다루므로 위치 계산을 위해 처음부터 \r\n을 쓴다

    private void History_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (History.SelectedIndex >= 0) ShowTranscript(History.SelectedIndex);
    }
    private void ShowTranscript(object sender, RoutedEventArgs e) => ShowTranscript(-1);

    /// <summary>번역을 포함한 전체 기록을 읽기 전용 창에 보여준다. 인식이 진행되면 내용이 함께 갱신된다. index가 0 이상이면 그 항목을 선택해 보여준다.</summary>
    private void ShowTranscript(int index)
    {
        if (transcript == null)
        {
            transcriptBox = new TextBox
            {
                Style = (Style)FindResource("Field"), IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, FontSize = 15,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(14, 10, 14, 10)
            };
            var copy = new Button { Content = "전체 복사", Style = (Style)FindResource("GhostButton"), HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
            copy.Click += (_, _) => { try { Clipboard.SetText(transcriptBox!.Text); } catch (System.Runtime.InteropServices.COMException) { } };
            var panel = new DockPanel { Margin = new Thickness(16) };
            DockPanel.SetDock(copy, Dock.Bottom); panel.Children.Add(copy); panel.Children.Add(transcriptBox);
            transcript = new Window { Title = "인식 기록 전체", Width = 760, Height = 620, Owner = this, Icon = Icon, FontFamily = FontFamily, Content = panel, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            transcript.SetResourceReference(BackgroundProperty, "BgBrush");
            transcript.Closed += (_, _) => { transcript = null; transcriptBox = null; };
            transcript.Show();
            RefreshTranscript(scrollToEnd: true);
        }
        else transcript.Activate();
        if (index >= 0 && index < items.Count && transcriptBox is { } box)
        {
            // 선택한 항목의 위치를 찾아 강조한다. 레이아웃이 끝난 뒤에 스크롤해야 정확하다.
            var start = items.Take(index).Sum(x => Entry(x).Length + 4); var length = Entry(items[index]).Length;
            Dispatcher.BeginInvoke(() => { box.Focus(); box.Select(start, length); box.ScrollToLine(box.GetLineIndexFromCharacterIndex(start)); }, System.Windows.Threading.DispatcherPriority.Loaded);
        }
    }

    /// <summary>팝업이 열려 있으면 내용을 새로 채운다. 맨 아래를 보고 있었으면 계속 따라가고, 위쪽을 읽는 중이면 위치를 유지한다.</summary>
    private void RefreshTranscript(bool scrollToEnd = false)
    {
        if (transcriptBox is not { } box) return;
        var atEnd = scrollToEnd || box.VerticalOffset + box.ViewportHeight >= box.ExtentHeight - 4;
        var offset = box.VerticalOffset;
        box.Text = string.Join("\r\n\r\n", items.Select(Entry));
        if (atEnd) box.ScrollToEnd(); else box.ScrollToVerticalOffset(offset);
    }
    #endregion

    #region OBS 자막 창
    /// <summary>녹색 배경의 별도 창을 열어 OBS에서 크로마키로 합성한다.</summary>
    private void OpenOverlay(object sender, RoutedEventArgs e)
    {
        if (overlay != null) { overlay.Activate(); return; }
        overlayText = new TextBlock { Text = Caption.Text, Foreground = Brushes.White, FontSize = 36, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        overlay = new Window { Title = "Live Caption OBS", Width = 1000, Height = 180, Background = Brushes.Lime, Content = overlayText };
        overlay.Closed += (_, _) => { overlay = null; overlayText = null; }; overlay.Show();
    }
    #endregion

    #region 저장 (SRT/TXT)
    /// <summary>SRT 시간 형식 hh:mm:ss,fff</summary>
    private static string Stamp(TimeSpan t) => $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00},{t.Milliseconds:000}";
    private void SaveSrt(object sender, RoutedEventArgs e) => Save("srt", string.Join("\r\n\r\n", items.Select((x,i) => $"{i+1}\r\n{Stamp(x.Start)} --> {Stamp(x.End)}\r\n{Show(x).Replace("\n", "\r\n")}")));
    private void SaveTxt(object sender, RoutedEventArgs e) => Save("txt", string.Join(Environment.NewLine, items.Select(x => Show(x).Replace("\n", Environment.NewLine))));
    private static void Save(string ext, string text) { var d = new SaveFileDialog { Filter = $"{ext.ToUpperInvariant()}|*.{ext}", DefaultExt = ext }; if (d.ShowDialog() == true) File.WriteAllText(d.FileName, text, new UTF8Encoding(true)); }
    #endregion

    #region 창 닫기
    /// <summary>인식 중이면 취소 후 종료를 기다렸다가 닫는다.</summary>
    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        SaveChoices();
        if (closing || recognition == null) return; e.Cancel = true; cancellation?.Cancel(); try { await recognition; } catch { } closing = true; Close();
    }
    #endregion
}
