using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using NKeeper.Api.Access;
using NKeeper.Api.Auditing;
using NKeeper.Api.Desktop;
using NKeeper.Api.RemoteSessions;

namespace NKeeper.Api.Controllers;

/// <param name="Name">The file's name on the drive, which differs when it was taken or Windows doesn't allow it.</param>
/// <param name="Folder">Where the remote computer finds it.</param>
public sealed record RdpUploadResponse(string Name, string Folder);

/// <summary>Uploads to the temporary drive of one of the user's open RDP sessions (see <see cref="RdpDrives"/>).</summary>
[ApiController]
[Authorize]
[Route("api/rdp/files")]
public sealed class RdpFilesController(IServiceProvider services, AuditLog audit) : ControllerBase
{
    /// <param name="uploadId">From the session's "connected" message.</param>
    [HttpPost("{uploadId}")]
    [RequestSizeLimit(RdpDrive.MaxFileBytes + (1024 * 1024))]
    [RequestFormLimits(MultipartBodyLengthLimit = RdpDrive.MaxFileBytes)]
    [ProducesResponseType<RdpUploadResponse>(StatusCodes.Status200OK)]
    public async Task<ActionResult<RdpUploadResponse>> Upload(string uploadId, IFormFile file, CancellationToken cancellationToken)
    {
        try
        {
            var drive = services.GetRequiredService<RdpDrives>().Find(uploadId, RequestUser.From(User).Id)
                ?? throw new SessionException(SessionErrorCodes.SessionNotFound, "This Remote Desktop session has ended. Reconnect and upload again.");
            await using var content = file.OpenReadStream();
            var name = await drive.SaveAsync(file.FileName, content, file.Length, cancellationToken);
            await audit.RecordAsync(new AuditEntry("rdp.upload", drive.HostId, $"{name} ({file.Length:N0} bytes)"));
            return new RdpUploadResponse(name, $@"\\tsclient\{RdpDrives.Name}");
        }
        catch (SessionException ex)
        {
            return this.SessionFailure(ex);
        }
    }
}
