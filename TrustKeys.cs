namespace DeWebPcShellPoc;

/// <summary>Public trust anchors. The private keys never live in this tree.</summary>
internal static class TrustKeys
{
    public const string UpdatePublicKeyBase64 =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEx8RHhYFOvDH99GE5GkvUx9ORl6jM7oQAFrf7oii6nznaOtanSDaIuU3TH8cbvpUkx47V1pFrmCdXeR9BHWrQ7A==";
    public const string PolicyKeyId = "pc-main-v1";
    public const string PolicyPublicKeyBase64 =
        "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEYLitDBq82OSphjRcgEQnXjFdsXiN44uMifRi//jcXnMwyXkfQoZnrrX4mwli57ADBIPSF1EKmVTBiUhURnH/bw==";
    public const string Registry = "0xd6EFb7adCc9c83dC4924Ad56f6a8E4e969b9ADB6";
    public const string Container = "0x685f01613654070D8974c1786F090Cee9343bEfF";
    public const string MainPath = "index.html";
    public const string ExpectedSha256 =
        "9123409a8dfdbb15a126d8c22f530d0447ac349f6785c6c8552f42c4294859ce";
}
