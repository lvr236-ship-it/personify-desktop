using System.Windows.Threading;
using PersonifyFromPC.Core;

namespace PersonifyFromPC.App;

/// <summary>
/// Une commande de l'interface (lumière, store, température) :
/// - regroupe les changements rapides (glisser un curseur, cliquer plusieurs fois sur +) en une seule écriture ;
/// - ignore les relectures du module pendant et juste après une action de l'utilisateur,
///   pour que le curseur ne "saute" pas en arrière ;
/// - suit le mode Auto (consigne NaN côté module) : en Auto, <see cref="Value"/> est la valeur
///   appliquée par le module, et toute action manuelle repasse en manuel.
/// </summary>
public sealed class ControlChannel
{
    private static readonly TimeSpan HoldAfterUserEdit = TimeSpan.FromSeconds(2.5);

    private readonly DispatcherTimer _debounce;
    private readonly Func<Func<ControlPoint, float?, Task>?> _captureSend;
    private Func<Task>? _pending;
    private DateTime _ignoreDeviceUntil = DateTime.MinValue;

    public ControlChannel(ControlPoint point, TimeSpan debounce, Func<Func<ControlPoint, float?, Task>?> captureSend)
    {
        Point = point;
        _captureSend = captureSend;
        _debounce = new DispatcherTimer { Interval = debounce };
        _debounce.Tick += async (_, _) => await FlushPendingAsync();
    }

    public ControlPoint Point { get; }
    public double Value { get; private set; }

    /// <summary>Faux tant qu'aucune valeur valide n'a été lue (affiché "n/a").</summary>
    public bool Known { get; private set; }

    /// <summary>Vrai si le module régule seul ce point (mode Auto).</summary>
    public bool IsAuto { get; private set; }

    public bool SupportsAuto => Point.SupportsAuto;

    public event Action? Changed;

    public void SetFromUser(double value)
    {
        var send = _captureSend();
        if (send is null)
            return;
        value = Math.Clamp(value, Point.Min, Point.Max);
        if (Known && !IsAuto && Math.Abs(value - Value) < 0.001)
            return;
        Value = value;
        Known = true;
        IsAuto = false;
        _ignoreDeviceUntil = DateTime.UtcNow + HoldAfterUserEdit;
        _debounce.Stop();
        _pending = () => send(Point, (float)value);
        _debounce.Start();
        Changed?.Invoke();
    }

    /// <summary>
    /// Active ou coupe le mode Auto. Couper l'Auto écrit la valeur affichée (celle que le module
    /// appliquait), ou le milieu de la plage si elle est inconnue : c'est ce qui repasse le module en manuel.
    /// </summary>
    public async Task SetAutoFromUserAsync(bool auto)
    {
        var send = _captureSend();
        if (send is null || !SupportsAuto || auto == IsAuto)
            return;
        _debounce.Stop();
        _pending = null;
        _ignoreDeviceUntil = DateTime.UtcNow + HoldAfterUserEdit;
        if (auto)
        {
            IsAuto = true;
            Changed?.Invoke();
            await send(Point, null);
        }
        else
        {
            SetFromUser(Known ? Value : (Point.Min + Point.Max) / 2);
        }
    }

    /// <param name="value">Consigne lue (ou, en Auto, valeur appliquée par le module) ; null si inconnue.</param>
    /// <param name="auto">Vrai si la consigne relue est NaN (mode Auto).</param>
    public void SetFromDevice(float? value, bool auto = false)
    {
        if (_debounce.IsEnabled || DateTime.UtcNow < _ignoreDeviceUntil)
            return;
        auto &= SupportsAuto;
        var known = value.HasValue;
        var newValue = value ?? Value;
        if (known == Known && auto == IsAuto && Math.Abs(newValue - Value) < 0.001)
            return;
        Known = known;
        Value = newValue;
        IsAuto = auto;
        Changed?.Invoke();
    }

    /// <summary>Oublie la valeur affichée (changement de pièce).</summary>
    public void Reset()
    {
        _debounce.Stop();
        _pending = null;
        _ignoreDeviceUntil = DateTime.MinValue;
        Known = false;
        IsAuto = false;
        Value = 0;
        Changed?.Invoke();
    }

    internal Task FlushPendingAsync()
    {
        _debounce.Stop();
        var pending = _pending;
        _pending = null;
        if (pending is null)
            return Task.CompletedTask;
        _ignoreDeviceUntil = DateTime.UtcNow + HoldAfterUserEdit;
        return pending();
    }
}
