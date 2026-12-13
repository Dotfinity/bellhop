using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Bellhop.Execution;
using Bellhop.Hosting;
using Bellhop.Http;
using Bellhop.Jobs;
using Bellhop.Nodes;
using Bellhop.Notifications;
using Bellhop.Queues;
using Bellhop.Scheduling;
using Bellhop.Storage;
using Bellhop.Throttling;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace Bellhop;

/// <summary>
/// Configures Bellhop inside <c>AddBellhop</c>: the store, the options, the client, the worker, the alerts and the jobs.
/// Registering does no I/O; the store is first used when the host starts.
/// </summary>
/// <remarks>
/// Every <c>AddBellhop</c> call on the same services configures the same Bellhop, so modules can each add their jobs.
/// Not thread-safe; configure Bellhop while services are being registered.
/// </remarks>
public sealed class BellhopBuilder
{
    private readonly BellhopRegistration _registration;

    internal BellhopBuilder(IServiceCollection services, BellhopRegistration registration)
    {
        Services = services;
        _registration = registration;
    }

    /// <summary>The services Bellhop is registered in, for store packages and extensions.</summary>
    public IServiceCollection Services { get; }

    /// <summary>
    /// Sets options in code. They are applied after the <c>Bellhop</c> configuration section is bound, so a value
    /// set here wins over configuration, whichever was added first.
    /// </summary>
    /// <param name="configure">Sets the options.</param>
    /// <returns>This builder.</returns>
    public BellhopBuilder Configure(Action<BellhopOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _registration.OptionsInCode.Add(configure);
        return this;
    }

    /// <summary>
    /// Uses the store the factory creates. The factory runs when the host starts, never while services are
    /// registered. Bellhop uses one store: configuring a second one throws.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The store works in one namespace (<see cref="IJobStore"/>), so the factory creates it for the node's,
    /// <see cref="BellhopOptions.Namespace"/>. A node with another namespace than the default refuses to start on a
    /// store that does not report <see cref="StoreCapabilities.Namespaces"/>.
    /// </para>
    /// <para>
    /// The host owns the store and disposes it with itself. It disposes it once for each of IJobStore and IJobIndex
    /// that was resolved, so a disposable store must, as IDisposable requires, ignore every call after the first.
    /// </para>
    /// </remarks>
    /// <param name="factory">Creates the store from the application's services.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">A store is already configured.</exception>
    public BellhopBuilder UseStore(Func<IServiceProvider, IJobStore> factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _registration.UseStore(factory, "a store from a factory");
        return this;
    }

    /// <summary>
    /// Uses the store the factory creates, as <see cref="UseStore(Func{IServiceProvider, IJobStore})"/> does, for a store
    /// package whose default <see cref="BellhopOptions.PayloadHardLimit"/> is lower than the core's: it replaces the
    /// default only, so a limit set in configuration or code still wins.
    /// </summary>
    /// <param name="factory">Creates the store from the application's services.</param>
    /// <param name="description">Names the store in the error a second store configuration throws.</param>
    /// <param name="defaultPayloadHardLimit">The store's default hard limit, in bytes.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">A store is already configured.</exception>
    internal BellhopBuilder UseStore(Func<IServiceProvider, IJobStore> factory, string description, long defaultPayloadHardLimit)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _registration.UseStore(factory, description, defaultPayloadHardLimit);
        return this;
    }

    /// <summary>
    /// Wraps the store Bellhop uses, whichever store is configured and whether before or after this call, for a package
    /// that adds to every store, such as Redis notifications. The IJobStore and IJobIndex services are then the wrapper.
    /// </summary>
    /// <param name="decorate">
    /// Creates the wrapper, when the host starts, from the application's services, the store, and whether the wrapper owns
    /// the store and so disposes it: it owns a store Bellhop created, and never an instance the application gave to
    /// <see cref="UseStore(IJobStore)"/>.
    /// </param>
    /// <param name="description">Names the wrapper in the error a second wrapping throws.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">The store is already wrapped.</exception>
    internal BellhopBuilder DecorateStore(Func<IServiceProvider, IJobStore, bool, IJobStore> decorate, string description)
    {
        ArgumentNullException.ThrowIfNull(decorate);
        _registration.DecorateStore(Services, decorate, description);
        return this;
    }

    /// <summary>
    /// Uses the given store. Nodes share an <see cref="InMemoryJobStore"/> by being given the same instance. The
    /// application owns the instance and disposes it. Bellhop uses one store: configuring a second one throws.
    /// </summary>
    /// <remarks>
    /// An <see cref="InMemoryJobStore"/> is used in the node's namespace (<see cref="BellhopOptions.Namespace"/>), over
    /// the instance's contents, so hosts given one instance under different namespaces share one store, each in its own
    /// namespace; the IJobStore and IJobIndex services are then the namespace's store, the instance itself for the
    /// default namespace. Any other store is used as given: the application creates it for the node's namespace.
    /// </remarks>
    /// <param name="store">The store.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">A store is already configured.</exception>
    public BellhopBuilder UseStore(IJobStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        _registration.UseStore(Services, store, $"the store instance {store.GetType().FullName}");
        return this;
    }

    /// <summary>
    /// Uses a new <see cref="InMemoryJobStore"/>, which is also what Bellhop uses when no store is configured. Its
    /// contents last as long as the host, which uses it in the node's namespace (<see cref="BellhopOptions.Namespace"/>).
    /// </summary>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">A store is already configured.</exception>
    public BellhopBuilder UseInMemoryStore()
    {
        _registration.UseStore(BellhopRegistration.CreateInMemoryStore, "the in-memory store");
        return this;
    }

    /// <summary>
    /// Registers <see cref="IJobClient"/>, <see cref="IQueueManager"/>, <see cref="IThrottleManager"/> and
    /// <see cref="IRecurringJobManager"/> for application code. A node with the client only creates jobs; it never runs
    /// them. Calling it again changes nothing.
    /// </summary>
    /// <returns>This builder.</returns>
    public BellhopBuilder AddClient()
    {
        _registration.HasClient = true;
        Services.TryAddSingleton<IJobClient, JobClient>();
        Services.TryAddSingleton<IQueueManager, QueueManager>();
        Services.TryAddSingleton<IThrottleManager, ThrottleManager>();
        Services.TryAddSingleton<IRecurringJobManager, RecurringJobManager>();
        return this;
    }

    /// <summary>
    /// Registers the worker, which runs jobs from its queues and the background duties, and the client, because
    /// handlers enqueue jobs. The worker options are read from the <c>Bellhop:Worker</c> configuration section; values
    /// set by <paramref name="configure"/> win over it. Calling it again adds to the same worker's configuration.
    /// </summary>
    /// <param name="configure">Sets the worker options in code, or null for configuration and defaults only.</param>
    /// <returns>This builder.</returns>
    public BellhopBuilder AddWorker(Action<BellhopWorkerOptions>? configure = null)
    {
        if (!_registration.HasWorker)
        {
            _registration.HasWorker = true;
            CodeOverConfiguration.Add<BellhopWorkerOptions>(
                Services,
                static (configuration, options) => configuration.GetSection(BellhopWorkerOptions.SectionName).Bind(options),
                _registration.WorkerOptionsInCode);
            Services.TryAddEnumerable(
                ServiceDescriptor.Singleton<IValidateOptions<BellhopWorkerOptions>, BellhopWorkerOptionsValidator>());
            Services.TryAddSingleton<PromotionDuty>();
            Services.TryAddSingleton<LeaseRecoveryDuty>();
            Services.TryAddSingleton<HeartbeatDuty>();
            Services.TryAddSingleton<RetentionCleanupDuty>();
            Services.TryAddSingleton<RecurringReconciler>();
            Services.TryAddSingleton<RecurringTrigger>();
            Services.TryAddSingleton<RecurringTriggerDuty>();
            Services.TryAddEnumerable(ServiceDescriptor.Singleton<INodeStartupStep, RecurringNameCheck>());
            Services.TryAddEnumerable(ServiceDescriptor.Singleton<INodeStartupStep, RecurringStartupReconciliation>());
            AddExecution();
            Services.TryAddSingleton<SlotUsage>();
            Services.TryAddSingleton<ClaimLoop>();
            Services.TryAddSingleton<BellhopWorker>();
        }

        if (configure is not null)
        {
            _registration.WorkerOptionsInCode.Add(configure);
        }

        return AddClient();
    }

    /// <summary>
    /// Registers the alerts: the notification rules and channels, the duty that evaluates the rules and the sender that
    /// delivers their notifications, apart from the client and the worker, so a node that only does alerts, or a web
    /// node, keeps alerting while no worker runs. Rules and channels are defined in <paramref name="configure"/> and in
    /// configuration sections <c>Bellhop:Notifications:Rules</c> and <c>Bellhop:Notifications:Channels</c>; one defined in
    /// both is the code's, as a whole. It also registers IHttpClientFactory and the named HttpClient
    /// <see cref="HttpRequestJob.DefaultClientName"/> that webhook channels send through by default, as
    /// <see cref="AddHttpJobs"/> does, once for both. Calling it again adds to the same alerts' rules and channels.
    /// </summary>
    /// <remarks>
    /// Among the running nodes with the alerts registration and rules, one at a time holds the store's notification
    /// lease, for LeaseDuration and renewed every LeaseDuration / 3, and only that node evaluates the rules and sends
    /// their deliveries, so one node notifies for the whole deployment. A node without the registration reads no rule and
    /// evaluates none. Channels are read once, at start; webhooks go only to hosts on
    /// <see cref="BellhopOptions.DestinationAllowlist"/>, under the rules of HTTP jobs' requests.
    /// </remarks>
    /// <param name="configure">Defines notification rules and channels in code, or null for configuration only.</param>
    /// <returns>This builder.</returns>
    public BellhopBuilder AddAlerts(Action<BellhopAlertsBuilder>? configure = null)
    {
        if (!_registration.HasAlerts)
        {
            _registration.HasAlerts = true;
            KeyedConfigurationSource<NotificationRulesConfiguration>.Register(Services, NotificationRulesConfiguration.SectionPath);
            KeyedConfigurationSource<NotificationChannelsConfiguration>.Register(Services, NotificationChannelsConfiguration.SectionPath);
            Services.TryAddSingleton<NotificationRules>();
            Services.TryAddSingleton<NotificationChannels>();
            Services.TryAddSingleton<NotificationTransport>();
            Services.TryAddSingleton<NotificationSender>();
            Services.TryAddSingleton<NotificationDuty>();
            AddDefaultHttpClient();
        }

        configure?.Invoke(new BellhopAlertsBuilder(_registration));
        return this;
    }

    /// <summary>
    /// Registers HTTP jobs: <see cref="HttpRequestJob"/> with its built-in handler, IHttpClientFactory, and the named
    /// HttpClient <see cref="HttpRequestJob.DefaultClientName"/>, which follows no redirect itself, keeps no cookies and
    /// has Microsoft.Extensions.Http's own request logging removed. A node that does not call it neither creates nor runs
    /// HTTP jobs. Calling it again changes nothing.
    /// </summary>
    /// <remarks>
    /// Requests go only to hosts on <see cref="BellhopOptions.DestinationAllowlist"/>, which is empty by default. A job
    /// that needs credentials references a registration of its own, opted in with <c>UseForBellhopHttpJobs(hosts)</c>
    /// listing the hosts the credentials are for.
    /// </remarks>
    /// <returns>This builder.</returns>
    public BellhopBuilder AddHttpJobs()
    {
        if (_registration.HasHttpJobs)
        {
            return this;
        }

        _registration.HasHttpJobs = true;
        AddJob(typeof(HttpRequestJob), typeof(HttpRequestJobHandler));
        AddDefaultHttpClient();
        return this;
    }

    /// <summary>
    /// Registers what HTTP jobs and webhook channels share, once for both: the outbound sender and the named HttpClient
    /// <see cref="HttpRequestJob.DefaultClientName"/>, which follows no redirect itself, keeps no cookies and has
    /// Microsoft.Extensions.Http's own request logging removed.
    /// </summary>
    private void AddDefaultHttpClient()
    {
        if (_registration.HasDefaultHttpClient)
        {
            return;
        }

        _registration.HasDefaultHttpClient = true;
        Services.TryAddSingleton<OutboundHttp>();
        Services.AddHttpClient(HttpRequestJob.DefaultClientName)
            .ConfigurePrimaryHttpMessageHandler(static () => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            .UseForBellhopHttpJobs();
    }

    /// <summary>
    /// Registers a job type with its handler: the job's stable name goes into the name table, and the handler is
    /// registered as a scoped service, so each execution gets its own. Registering the same pair again changes nothing.
    /// </summary>
    /// <typeparam name="TJob">The job type, implementing IJob or IJob&lt;TResult&gt;.</typeparam>
    /// <typeparam name="THandler">Its handler, implementing the matching IJobHandler interface.</typeparam>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">
    /// The types do not form a job and its handler, the job type already has another handler, or its name or an alias
    /// is already used by another job type.
    /// </exception>
    public BellhopBuilder AddJob<
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] TJob,
        [DynamicallyAccessedMembers(_handlerMembers)] THandler>()
        where TJob : notnull
        where THandler : class
    {
        AddJob(typeof(TJob), typeof(THandler));
        return this;
    }

    /// <summary>
    /// Registers every handler in the assembly that contains <typeparamref name="T"/>, with the job type it handles,
    /// as <see cref="AddJob{TJob, THandler}"/> does. Call it once per assembly; a handler may handle a job type from
    /// another assembly. A job type with no handler in the scanned assemblies is not registered, so this node cannot
    /// create or run it.
    /// </summary>
    /// <typeparam name="T">Any type in the assembly to scan.</typeparam>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">
    /// A type of the assembly cannot be loaded, or a handler cannot be registered (see <see cref="AddJob{TJob, THandler}"/>).
    /// </exception>
    [RequiresUnreferencedCode("Scanning finds handlers by reflection, and trimming can remove them. Register each job with AddJob<TJob, THandler>() in a trimmed application.")]
    public BellhopBuilder AddJobsFromAssemblyContaining<T>()
    {
        var assembly = typeof(T).Assembly;
        Type[] types;
        try
        {
            types = assembly.GetTypes();
        }
        catch (ReflectionTypeLoadException exception)
        {
            var reasons = exception.LoaderExceptions.OfType<Exception>().Select(e => e.Message).Distinct(StringComparer.Ordinal);
            throw new InvalidOperationException(
                $"Bellhop cannot scan {assembly.FullName} for job handlers, because some of its types cannot be loaded: " +
                $"{string.Join(" ", reasons)}",
                exception);
        }

        foreach (var handler in types.Where(IsHandlerClass).OrderBy(t => t.FullName, StringComparer.Ordinal))
        {
            foreach (var handled in handler.GetInterfaces().Where(IsHandlerInterface))
            {
                AddJob(handled.GetGenericArguments()[0], handler);
            }
        }

        return this;
    }

    /// <summary>
    /// Adds execution middleware that runs around the handler of every job. Middleware runs in registration order, the
    /// first registered outermost, and is resolved from each execution's dependency-injection scope. It is registered
    /// as a scoped service unless the application registered the type itself.
    /// </summary>
    /// <typeparam name="TMiddleware">The middleware.</typeparam>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">The middleware type is already added.</exception>
    public BellhopBuilder UseMiddleware<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TMiddleware>()
        where TMiddleware : class, IJobMiddleware
    {
        AddMiddleware(typeof(TMiddleware), appliesTo: null);
        return this;
    }

    /// <summary>
    /// Adds execution middleware that runs around the handler of the job types <paramref name="jobTypes"/> accepts,
    /// and never around any other, as <see cref="UseMiddleware{TMiddleware}()"/> does for every job.
    /// </summary>
    /// <typeparam name="TMiddleware">The middleware.</typeparam>
    /// <param name="jobTypes">
    /// Whether the middleware runs for a registered job type; called once per job type, when the first job of that type
    /// runs on this node. An exception it throws fails that execution.
    /// </param>
    /// <returns>This builder.</returns>
    /// <exception cref="InvalidOperationException">The middleware type is already added.</exception>
    public BellhopBuilder UseMiddleware<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TMiddleware>(
        Func<Type, bool> jobTypes)
        where TMiddleware : class, IJobMiddleware
    {
        ArgumentNullException.ThrowIfNull(jobTypes);
        AddMiddleware(typeof(TMiddleware), jobTypes);
        return this;
    }

    /// <summary>
    /// Sets a job type's metadata in code. A value set here wins over the same value set by an attribute on the job
    /// type, whether it is called before or after the type is registered. The type must be registered by the time the
    /// host starts, or the start fails.
    /// </summary>
    /// <typeparam name="TJob">The job type.</typeparam>
    /// <param name="configure">Sets the metadata.</param>
    /// <returns>This builder.</returns>
    public BellhopBuilder ConfigureJob<TJob>(Action<JobMetadataBuilder> configure)
        where TJob : notnull
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(_registration.Jobs.Configure(typeof(TJob)));
        return this;
    }

    /// <summary>
    /// Declares a recurring job of <typeparamref name="TJob"/> in code. A declaration with the same name in a
    /// [Recurring] attribute on the job type is replaced by this one. The job type must be registered by the time the
    /// host starts, and no other job type may declare the same recurring name, or the start fails.
    /// </summary>
    /// <typeparam name="TJob">The registered job type each run creates.</typeparam>
    /// <param name="name">The recurring job's name, unique among recurring jobs.</param>
    /// <param name="schedule">When it occurs, such as <c>Cron.Daily(3)</c> or <c>Schedule.Every(...)</c>.</param>
    /// <param name="job">The payload each run gets, or null for none.</param>
    /// <param name="options">How the schedule is evaluated and the job's policies; UTC and the default policies when null.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">The name is blank or padded, or an option such as the time zone is invalid.</exception>
    /// <exception cref="InvalidOperationException">This job type already declares a recurring job with the name in code.</exception>
    public BellhopBuilder AddRecurring<TJob>(string name, ISchedule schedule, TJob? job = default, RecurringJobOptions? options = null)
        where TJob : notnull
    {
        ArgumentNullException.ThrowIfNull(schedule);
        if (!JobMetadataRules.IsValidIdentifier(name))
        {
            throw new ArgumentException(
                $"{JobMetadataRules.Quote(name)} is not a valid recurring job name: it must not be blank or start or end with whitespace.",
                nameof(name));
        }

        options ??= RecurringJobOptions.Default;
        try
        {
            options.Validate();
        }
        catch (ArgumentException exception)
        {
            throw new ArgumentException($"The recurring job \"{name}\" has invalid options: {exception.Message}", nameof(options), exception);
        }

        var metadata = _registration.Jobs.Configure(typeof(TJob));
        if (metadata.Metadata.Recurring.ContainsKey(name))
        {
            throw new InvalidOperationException(
                $"AddRecurring was called twice for the recurring job \"{name}\" of {typeof(TJob).FullName}; declare it once.");
        }

        metadata.Recurring(name, schedule, job, options);
        return this;
    }

    /// <summary>
    /// Declares a recurring job of <typeparamref name="TJob"/> in code, with its schedule as text: a cron expression of
    /// 5 or 6 fields, or <c>@every</c> and an interval such as <c>@every 00:15:00</c>. Otherwise as
    /// <see cref="AddRecurring{TJob}(string, ISchedule, TJob, RecurringJobOptions)"/>.
    /// </summary>
    /// <typeparam name="TJob">The registered job type each run creates.</typeparam>
    /// <param name="name">The recurring job's name, unique among recurring jobs.</param>
    /// <param name="schedule">The schedule's text.</param>
    /// <param name="job">The payload each run gets, or null for none.</param>
    /// <param name="options">How the schedule is evaluated and the job's policies; UTC and the default policies when null.</param>
    /// <returns>This builder.</returns>
    /// <exception cref="ArgumentException">The schedule cannot be read, the name is blank or padded, or an option such as the time zone is invalid.</exception>
    /// <exception cref="InvalidOperationException">This job type already declares a recurring job with the name in code.</exception>
    public BellhopBuilder AddRecurring<TJob>(string name, string schedule, TJob? job = default, RecurringJobOptions? options = null)
        where TJob : notnull
    {
        ArgumentNullException.ThrowIfNull(schedule);
        ISchedule parsed;
        try
        {
            parsed = Schedule.Parse(schedule);
        }
        catch (FormatException exception)
        {
            throw new ArgumentException($"The recurring job {JobMetadataRules.Quote(name)} has an invalid schedule: {exception.Message}", nameof(schedule), exception);
        }

        return AddRecurring(name, parsed, job, options);
    }

    /// <summary>
    /// Makes every enqueue run its job in the enqueue call (Inline execution), for Bellhop.Testing, which offers it, and
    /// registers the client. A node that also runs the worker's loops fails to start, as they could claim the job first.
    /// </summary>
    internal BellhopBuilder EnableInlineExecution()
    {
        _registration.RunsJobsInline = true;
        AddExecution();
        return AddClient();
    }

    /// <summary>
    /// Registers the worker, as <see cref="AddWorker"/> does, for a test harness that drives it: the node runs the worker's
    /// startup steps but none of its loops, and the harness promotes, triggers and runs jobs in its own calls.
    /// </summary>
    internal BellhopBuilder AddWorkerDrivenByCaller()
    {
        _registration.IsDrivenByCaller = true;
        return AddWorker();
    }

    private const DynamicallyAccessedMemberTypes _handlerMembers =
        DynamicallyAccessedMemberTypes.Interfaces | DynamicallyAccessedMemberTypes.PublicConstructors;

    private void AddExecution()
    {
        Services.TryAddSingleton<JobExecutor>();
        Services.TryAddSingleton(_ => RetryJitter.CreateRandom());
        Services.TryAddSingleton<RetryDecider>();
        Services.TryAddSingleton<IRetryPolicy, DefaultRetryPolicy>();
        Services.TryAddSingleton<OutcomeReporter>();
        Services.TryAddSingleton<InlineRunner>();
    }

    private void AddJob(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.Interfaces)] Type jobType,
        [DynamicallyAccessedMembers(_handlerMembers)] Type handlerType)
    {
        var registration = _registration.Jobs.Register(jobType, handlerType);
        Services.TryAddScoped(registration.HandlerServiceType, registration.HandlerType);
    }

    private void AddMiddleware(
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] Type middlewareType, Func<Type, bool>? appliesTo)
    {
        // Twice in one pipeline would run it twice per execution, in an order nobody chose.
        if (_registration.Middleware.Exists(m => m.Type == middlewareType))
        {
            throw new InvalidOperationException(
                $"The execution middleware {middlewareType.FullName} is already added; add each middleware once.");
        }

        _registration.Middleware.Add(new MiddlewareRegistration(middlewareType, appliesTo));
        Services.TryAddScoped(middlewareType);
    }

    private static bool IsHandlerClass(Type type) => type is { IsClass: true, IsAbstract: false, ContainsGenericParameters: false };

    private static bool IsHandlerInterface(Type type) =>
        type.IsGenericType &&
        (type.GetGenericTypeDefinition() == typeof(IJobHandler<>) || type.GetGenericTypeDefinition() == typeof(IJobHandler<,>));
}
