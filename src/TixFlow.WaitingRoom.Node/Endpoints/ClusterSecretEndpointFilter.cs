using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using TixFlow.WaitingRoom.Node.Cluster;
using TixFlow.WaitingRoom.Node.Configuration;

namespace TixFlow.WaitingRoom.Node.Endpoints;

/// <summary>
/// Endpoint filter enforcing shared-secret authentication (<c>X-Cluster-Secret</c>) with
/// constant-time comparison across internal inter-node routes and cluster client routes.
/// </summary>
public sealed class ClusterSecretEndpointFilter(IOptions<NodeRuntimeOptions> options) : IEndpointFilter
{
    private readonly byte[] _expectedSecretBytes = string.IsNullOrEmpty(options.Value.ClusterSecret)
        ? []
        : Encoding.UTF8.GetBytes(options.Value.ClusterSecret);

    public ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        if (_expectedSecretBytes.Length == 0)
        {
            return next(context);
        }

        var provided = context.HttpContext.Request.Headers[HttpClusterDispatcher.ClusterSecretHeader].FirstOrDefault();
        if (string.IsNullOrEmpty(provided))
        {
            return ValueTask.FromResult<object?>(Results.Unauthorized());
        }

        var providedBytes = Encoding.UTF8.GetBytes(provided);
        if (providedBytes.Length != _expectedSecretBytes.Length
            || !CryptographicOperations.FixedTimeEquals(providedBytes, _expectedSecretBytes))
        {
            return ValueTask.FromResult<object?>(Results.StatusCode(StatusCodes.Status403Forbidden));
        }

        return next(context);
    }
}
