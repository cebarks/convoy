namespace Convoy
{
    /// <summary>
    /// The game's HTTP request handler moved between SPT generations: SPT 3.x ships it as
    /// <c>SPT.Common.Http.RequestHandler</c>, SPT5 ships it as <c>SPTushonka.Common.Http.RequestHandler</c>.
    /// Both expose the same static <c>Host</c>/<c>SessionId</c>. The shim keeps the sync
    /// logic platform-agnostic; the build picks the right one per target framework.
    /// </summary>
    internal static class Platform
    {
#if NET10_0_OR_GREATER
        public static string ServerHost => SPTushonka.Common.Http.RequestHandler.Host;
        public static string SessionId => SPTushonka.Common.Http.RequestHandler.SessionId;
#else
        public static string ServerHost => SPT.Common.Http.RequestHandler.Host;
        public static string SessionId => SPT.Common.Http.RequestHandler.SessionId;
#endif
    }
}
