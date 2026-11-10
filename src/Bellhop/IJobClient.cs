using System.Diagnostics.CodeAnalysis;

namespace Bellhop;

/// <summary>
/// Creates jobs. Inject it where application code enqueues or schedules work; it is registered by
/// <see cref="BellhopBuilder.AddClient"/> and by <see cref="BellhopBuilder.AddWorker(Action{BellhopWorkerOptions})"/>.
/// </summary>
[SuppressMessage("Design", "CA1040:Avoid empty interfaces", Justification = "The preview registers the client before its scheduling members exist.")]
public interface IJobClient;
