namespace DeskBuds.Protocol;

public enum QcyWireProtocol
{
    /// <summary>Moldura <c>FF len (op len params)+</c> — N70 e modelos com serviço A001.</summary>
    QcyFrame,

    /// <summary>RCSP da Jieli (<c>FE DC BA … EF</c>) — QCY Buds no serviço A002.</summary>
    JieliRcsp,
}

/// <summary>Onde ficam os canais de comando/resposta em cada família de firmware QCY.</summary>
public sealed record QcyServiceLayout(
    string Name,
    Guid Service,
    Guid Command,
    Guid Notification,
    QcyWireProtocol Protocol,
    bool Verified)
{
    /// <summary>A001 · 1001/1002 — MeloBuds N70 e a maioria dos modelos atuais (validado pelo upstream).</summary>
    public static QcyServiceLayout Standard { get; } = new(
        Loc.T("A001 (padrão QCY)", "A001 (QCY standard)"),
        QcyUuids.MainService,
        QcyUuids.Command,
        QcyUuids.Notification,
        QcyWireProtocol.QcyFrame,
        Verified: true);

    /// <summary>
    /// A002 · 0001/0002 — periférico "QCY Buds-APP" (vendor 6518, firmware V0.2.0.5).
    /// Protocolo RCSP da Jieli, verificado por captura do app oficial em 2026-12-01.
    /// </summary>
    public static QcyServiceLayout AppPeripheral { get; } = new(
        "A002 (QCY Buds · Jieli RCSP)",
        QcyUuids.AppService,
        QcyUuids.AppCommand,
        QcyUuids.AppNotification,
        QcyWireProtocol.JieliRcsp,
        Verified: true);

    public static IReadOnlyList<QcyServiceLayout> All { get; } = [Standard, AppPeripheral];

    public static QcyServiceLayout ForService(Guid service) =>
        All.FirstOrDefault(layout => layout.Service == service) ?? Standard;
}
