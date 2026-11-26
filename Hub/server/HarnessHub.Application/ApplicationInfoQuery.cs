using HarnessHub.Contracts;

namespace HarnessHub.Application;

public sealed class ApplicationInfoQuery : IApplicationInfoQuery
{
    public ApplicationInfo GetApplicationInfo()
    {
        return new ApplicationInfo(ContractInfo.ProductName, ContractInfo.Version);
    }
}
