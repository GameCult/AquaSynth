using AquaSynth.Dings;

namespace AquaSynthDingsMcp;

public sealed class DingService(IDingsHostClient host)
{
    public async Task<object> PlayAsync(string eventId, string instrumentId, float gain, CancellationToken cancellationToken)
    {
        var response = await host.SendAsync(new(DingsProtocol.Version, DingsCommandKind.Play, eventId, instrumentId, gain), cancellationToken);
        EnsureSuccess(response);
        return new { playbackId = response.PlaybackId, eventId, instrumentId, response.Status, response.HostProcessId };
    }

    public async Task<DingsResponse> StopAllAsync(CancellationToken cancellationToken) => EnsureSuccess(await host.SendAsync(new(DingsProtocol.Version, DingsCommandKind.StopAll), cancellationToken));
    public async Task<DingsResponse> GetVolumeAsync(CancellationToken cancellationToken) => EnsureSuccess(await host.SendAsync(new(DingsProtocol.Version, DingsCommandKind.GetVolume), cancellationToken));
    public async Task<DingsResponse> SetVolumeAsync(float volume, CancellationToken cancellationToken) => EnsureSuccess(await host.SendAsync(new(DingsProtocol.Version, DingsCommandKind.SetVolume, Value: volume), cancellationToken));
    public async Task<DingsResponse> SetMutedAsync(bool muted, CancellationToken cancellationToken) => EnsureSuccess(await host.SendAsync(new(DingsProtocol.Version, DingsCommandKind.SetMuted, Value: muted ? 1 : 0), cancellationToken));

    private static DingsResponse EnsureSuccess(DingsResponse response)
    {
        if (!response.Succeeded) throw new InvalidOperationException(response.Message);
        return response;
    }
}
