namespace Sheath.Cli
{
    internal static class ExitCodes
    {
        public const int Success = 0;
        public const int GeneralError = 1;
        public const int InvalidArguments = 2;
        public const int ConfigCheckFailed = 3;
        public const int PermissionDenied = 4;
        public const int ServiceUnavailable = 5;
        public const int Timeout = 6;
    }
}
