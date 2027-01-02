using System.Windows;
using System.Windows.Input;

namespace Wayu;

internal record ConfirmPrompt(string Title, string Message, bool Dangerous = true);
internal record ChoicePrompt<T>(string Title, string Message, T[] Choices, T Selected);

public partial class MainWindow
{
    internal Func<ConfirmPrompt, CancellationToken, Task<bool>>? ConfirmDialogHandler { get; set; }
    internal Func<ChoicePrompt<VoiceOutputChoice>, CancellationToken, Task<VoiceOutputChoice?>>? PickDeviceDialogHandler { get; set; }
    TaskCompletionSource<object?>? pendingDialog;
    IInputElement? priorFocus;

    internal async Task<bool> ConfirmDialogAsync(ConfirmPrompt prompt, CancellationToken ct = default) =>
        await ShowDialogAsync(prompt, null, null, ct, ConfirmDialogHandler is { } handler
            ? async token => await handler(prompt, token) : null) is true;

    internal async Task<T?> PickChoiceDialogAsync<T>(ChoicePrompt<T> prompt, CancellationToken ct) where T : class =>
        await ShowDialogAsync(new(prompt.Title, prompt.Message, false), prompt.Choices, prompt.Selected, ct,
            prompt is ChoicePrompt<VoiceOutputChoice> devices && PickDeviceDialogHandler is { } handler
                ? async token => await handler(devices, token) : null) as T;

    async Task<object?> ShowDialogAsync(ConfirmPrompt prompt, object[]? choices, object? selected,
        CancellationToken ct, Func<CancellationToken, Task<object?>>? handler)
    {
        if (closing || SelfTestOpen || ct.IsCancellationRequested || pendingDialog != null || UpdateLayer.Visibility == Visibility.Visible ||
            handler == null && (!IsVisible || WindowState == WindowState.Minimized)) return null;
        var source = pendingDialog = new(TaskCreationOptions.RunContinuationsAsynchronously);
        priorFocus = Keyboard.FocusedElement;
        Workspace.IsEnabled = false;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        void Cancel()
        {
            if (pendingDialog == source) EndDialog(null);
        }
        using var registration = ct.Register(() =>
        {
            if (Dispatcher.CheckAccess()) Cancel();
            else Dispatcher.InvokeAsync(Cancel);
        });
        try
        {
            // Register may invoke Cancel synchronously if cancellation raced the initial check.
            if (pendingDialog != source) return null;
            if (handler != null)
            {
                var answer = handler(lifetime.Token);
                if (await Task.WhenAny(source.Task, answer) == answer && pendingDialog == source)
                    EndDialog(await answer);
            }
            else
            {
                DialogAccept.SetResourceReference(StyleProperty, prompt.Dangerous ? typeof(System.Windows.Controls.Button) : "Primary");
                DialogAccept.SetResourceReference(ForegroundProperty, prompt.Dangerous ? "WarningInk" : "OnAccent");
                DialogTitle.Text = prompt.Title;
                DialogMessage.Text = prompt.Message;
                DialogChoices.DisplayMemberPath = choices is VoiceOutputChoice[] ? nameof(VoiceOutputChoice.Label) : "";
                DialogChoices.ItemsSource = choices;
                DialogChoices.SelectedItem = selected;
                DialogChoices.Visibility = choices == null ? Visibility.Collapsed : Visibility.Visible;
                Motion.ShowDialog(DialogLayer, DialogCard);
                DialogLayer.UpdateLayout();
                if (choices != null) DialogChoices.Focus();
                else (prompt.Dangerous ? DialogCancel : DialogAccept).Focus();
            }
            var result = await source.Task;
            return closing || ct.IsCancellationRequested || WindowState == WindowState.Minimized ||
                handler == null && !IsVisible ? null : result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return null; }
        finally
        {
            if (pendingDialog == source) EndDialog(null);
            lifetime.Cancel();
        }
    }

    void EndDialog(object? result)
    {
        if (pendingDialog is not { } source) return;
        pendingDialog = null;
        DialogLayer.Visibility = Visibility.Collapsed;
        DialogChoices.ItemsSource = null;
        Workspace.IsEnabled = true;
        if (IsVisible && !closing && priorFocus is UIElement { IsEnabled: true, IsVisible: true } element) element.Focus();
        priorFocus = null;
        source.TrySetResult(result);
    }

    void DialogClick(object sender, RoutedEventArgs e) =>
        EndDialog(sender != DialogAccept ? null : DialogChoices.ItemsSource == null ? true : DialogChoices.SelectedItem);

    void DialogKeyDown(object sender, KeyEventArgs e)
    {
        if (DialogChoices.IsDropDownOpen) return;
        if (e.Key == Key.Escape) EndDialog(null);
        else if (e.Key == Key.Enter) DialogClick(DialogCancel.IsKeyboardFocused ? DialogCancel : DialogAccept, e);
        else return;
        e.Handled = true;
    }
}
