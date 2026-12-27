namespace MediaHub;

/// <summary>Les versions que le hub annonce : celle du hub (le contrat de media_hub qu'il reprend) et celle de l'API, qui n'augmente qu'en cas de rupture.</summary>
public static class HubInfo
{
    public const string Version = "0.59.2";
    public const int ApiVersion = 1;
}
