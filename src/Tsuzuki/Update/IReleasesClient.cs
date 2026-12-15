using System;
using System.Threading.Tasks;

namespace Tsuzuki.Update
{
    public interface IReleasesClient
    {
        Task<Version> GetLastVersionAsync();
    }
}
