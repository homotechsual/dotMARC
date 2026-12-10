namespace DotMarc.Data;

public enum DomainMailPreset { NoEmail, NoSending, NoReceiving }

public static class DomainMailPresets
{
    public static string Label(DomainMailPreset preset) => preset switch
    {
        DomainMailPreset.NoEmail => "No email",
        DomainMailPreset.NoSending => "No sending",
        DomainMailPreset.NoReceiving => "No receiving",
        _ => throw new ArgumentOutOfRangeException(nameof(preset))
    };

    public static void Apply(Domain domain, DomainMailPreset preset)
    {
        if (!Enum.IsDefined(preset)) throw new ArgumentOutOfRangeException(nameof(preset));
        if (preset is DomainMailPreset.NoEmail or DomainMailPreset.NoSending)
        {
            domain.SendingProhibited = true;
            domain.IsMonitored = false;
        }
        if (preset is DomainMailPreset.NoEmail or DomainMailPreset.NoReceiving)
            domain.ReceivingProhibited = true;
    }
}
