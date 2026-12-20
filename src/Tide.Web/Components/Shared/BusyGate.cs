using Tide.Web.Services;

namespace Tide.Web.Components.Shared;

/// <summary>
/// One change at a time on an administration page: a second click while one runs (a double-click on Add) does nothing,
/// so nothing is added twice, and the page's buttons are disabled meanwhile (Busy). After a change the page's data is
/// read again (its reload), so what's drawn matches; a change that changes nothing stored (a test fetch) passes
/// reload: false. A failure is said in a toast, unless the page's handler deals with it (a thing already removed by
/// someone else, said in words of its own). A slow change names its button (On) and says what it's doing (Text), for
/// the button's spinner and a screen reader.
/// </summary>
public sealed class BusyGate(ToastService toasts, Func<Task>? readAgain = null)
{
    /// <summary>A change is running.</summary>
    public bool Busy { get; private set; }

    /// <summary>Which button's change is running (a source's id for its poll), for its spinner.</summary>
    public string? On { get; private set; }

    /// <summary>What the running change is doing ("Polling NCSC…"), for a screen reader.</summary>
    public string? Text { get; private set; }

    /// <summary>Runs <paramref name="change"/> unless one is running already, then reads the page's data again; true if
    /// the change was made. <paramref name="handled"/> takes an error of the change it deals with itself (true), which
    /// then isn't toasted. A reading again that fails is toasted on its own: the change was made all the same, so what
    /// it made (a token to show, a form to empty) mustn't be dropped as if it hadn't.</summary>
    public async Task<bool> Run(Func<Task> change, bool reload = true, string? on = null, string? text = null, Func<Exception, bool>? handled = null)
    {
        if (Busy) return false;
        (Busy, On, Text, Handled) = (true, on, text, null);
        try
        {
            try { await change(); }
            catch (Exception ex)
            {
                if (handled?.Invoke(ex) == true) Handled = ex;
                else toasts.Error(UserFacingError.For(ex));
                return false;
            }
            if (reload) await Reload();
            return true;
        }
        finally { (Busy, On, Text) = (false, null, null); }
    }

    /// <summary>The last change's error that its page dealt with itself (Run's handled said true), or null: for the page to
    /// say what follows from it (the item was gone, a colleague's edit came first) once Run is done.</summary>
    public Exception? Handled { get; private set; }

    /// <summary>Reads the page's data again, unless a change is running (it reads it again itself): after a change that
    /// failed because what it was on had gone, so the list shows it gone. A failure is toasted.</summary>
    public async Task ReadAgain()
    {
        if (Busy) return;
        Busy = true;
        try { await Reload(); }
        finally { Busy = false; }
    }

    private async Task Reload()
    {
        if (readAgain is null) return;
        try { await readAgain(); }
        catch (Exception ex) { toasts.Error(UserFacingError.For(ex)); }
    }
}
