using OptimizationTool.Desktop.Bridge;

namespace OptimizationTool.Desktop;

/// <summary>
/// S-10: <see cref="INativeConfirm"/> as Windows' own message box: Yes/No (MB_YESNO), No as the default (MB_DEFBUTTON2),
/// titled "Optimus", owned by the app window and shown on its thread. Anything but Yes is false.
/// </summary>
internal sealed class WinFormsNativeConfirm(Form owner) : INativeConfirm
{
    public Task<bool> ConfirmAsync(string text, CancellationToken ct)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (owner.IsDisposed || ct.IsCancellationRequested) { tcs.SetResult(false); return tcs.Task; }
        try
        {
            owner.BeginInvoke(() =>
            {
                try
                {
                    if (owner.IsDisposed || ct.IsCancellationRequested) { tcs.TrySetResult(false); return; }
                    var answer = MessageBox.Show(owner, text, NativeConfirmText.Title, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
                    tcs.TrySetResult(answer == DialogResult.Yes);
                }
                catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
                {
                    tcs.TrySetResult(false);
                }
            });
        }
        catch (InvalidOperationException)
        {
            tcs.TrySetResult(false);
        }
        return tcs.Task;
    }
}
