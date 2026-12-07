namespace EarTailPhysics;

internal sealed record ClientBuild(int Load, int Unload, int Jobs, int Wind, int Pose, int FinalizePose,
    int Constraints, int AddRef, int Release, int FindBone, int Ray, int Sweep)
{
    internal static ClientBuild? FromHash(string sha256) => sha256 switch
    {
        // 国服 2026.11.03
        "52042b60631cf2c48851b3aaee36e9ec4fedd6d7f2c68f0e9a8c3befb0af9f98" =>
            new(0x18B9800, 0x18BAB30, 0x18B96D0, 0x5FC130, 0x1BE66E0, 0x1BE7560,
                0x1BE6030, 0x2FEA70, 0x2FEA40, 0x25A5B0, 0x5F1670, 0x5F1790),
        // 国服 2026.11.25
        "15a24e8e26491b0cd0cb210897b8cc3540b786cf9d982e4102f6681fefdb3fb4" =>
            new(0x18B8920, 0x18B9C50, 0x18B87F0, 0x5FB380, 0x1BE5980, 0x1BE6800,
                0x1BE52D0, 0x2FEDB0, 0x2FED80, 0x25A8F0, 0x5F08C0, 0x5F09E0),
        _ => null
    };
}
