#nullable enable

namespace Frame.Core
{
    public readonly struct HotUpdateCheckStarted
    {
        public HotUpdateCheckStarted(string codePackageName) => CodePackageName = codePackageName;
        public string CodePackageName { get; }
    }

    public readonly struct HotUpdateCheckSucceeded
    {
        public HotUpdateCheckSucceeded(string version, int buildNumber, string codePackageName)
        {
            Version = version;
            BuildNumber = buildNumber;
            CodePackageName = codePackageName;
        }

        public string Version { get; }
        public int BuildNumber { get; }
        public string CodePackageName { get; }
    }

    public readonly struct HotUpdateActivationStarted
    {
        public HotUpdateActivationStarted(string version, int buildNumber)
        {
            Version = version;
            BuildNumber = buildNumber;
        }

        public string Version { get; }
        public int BuildNumber { get; }
    }

    public readonly struct HotUpdateActivationSucceeded
    {
        public HotUpdateActivationSucceeded(string version, int buildNumber)
        {
            Version = version;
            BuildNumber = buildNumber;
        }

        public string Version { get; }
        public int BuildNumber { get; }
    }

    public readonly struct HotUpdateActivationFailed
    {
        public HotUpdateActivationFailed(string version, int buildNumber, string reason)
        {
            Version = version;
            BuildNumber = buildNumber;
            Reason = reason;
        }

        public string Version { get; }
        public int BuildNumber { get; }
        public string Reason { get; }
    }

    public readonly struct HotUpdateRollbackStarted
    {
        public HotUpdateRollbackStarted(string version, int buildNumber)
        {
            Version = version;
            BuildNumber = buildNumber;
        }

        public string Version { get; }
        public int BuildNumber { get; }
    }

    public readonly struct HotUpdateRollbackCompleted
    {
        public HotUpdateRollbackCompleted(string version, int buildNumber, bool restartRequired)
        {
            Version = version;
            BuildNumber = buildNumber;
            RestartRequired = restartRequired;
        }

        public string Version { get; }
        public int BuildNumber { get; }
        public bool RestartRequired { get; }
    }
}
