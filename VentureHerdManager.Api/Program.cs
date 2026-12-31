using Microsoft.EntityFrameworkCore;
using VentureHerdManager.Api.Data;
using VentureHerdManager.Api.Models;
using VentureHerdManager.Api.Services;

// Force redeploy with updated CORS config
var builder = WebApplication.CreateBuilder(args);

// Controllers
builder.Services.AddControllers();
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<DemoSessionContext>();

// Database
var isDemoMode = builder.Configuration.GetValue<bool>("DemoMode:Enabled");
var defaultConnectionString =
    builder.Configuration["ConnectionStrings__DefaultConnection"]
    ?? builder.Configuration.GetConnectionString("DefaultConnection")
    ?? builder.Configuration["ConnectionStrings:DefaultConnection"];

var demoConnectionString =
    builder.Configuration["ConnectionStrings__DemoConnection"]
    ?? builder.Configuration.GetConnectionString("DemoConnection")
    ?? builder.Configuration["ConnectionStrings:DemoConnection"];

// Safety rule:
// - Always prefer DefaultConnection for production and normal operation.
// - Only use DemoConnection when DemoMode is enabled AND DemoConnection is explicitly configured.
var connectionString =
    isDemoMode && !string.IsNullOrWhiteSpace(demoConnectionString)
        ? demoConnectionString
        : defaultConnectionString;

if (isDemoMode && string.IsNullOrWhiteSpace(demoConnectionString))
{
    throw new InvalidOperationException(
        "DemoMode is enabled but ConnectionStrings__DemoConnection is not configured.");
}

if (string.IsNullOrWhiteSpace(connectionString))
{
    throw new InvalidOperationException(
        "No database connection string configured. Set ConnectionStrings__DefaultConnection (or ConnectionStrings:DefaultConnection). " +
        "For demo mode, also configure ConnectionStrings__DemoConnection.");
}

builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseSqlServer(
        connectionString,
        sqlServerOptions => sqlServerOptions.EnableRetryOnFailure(
            maxRetryCount: 6,
            maxRetryDelay: TimeSpan.FromSeconds(30),
            errorNumbersToAdd: null)));

// Services
builder.Services.AddScoped<AnimalService>();
builder.Services.AddScoped<AnimalSnapshotService>();
builder.Services.AddScoped<HeatService>();
builder.Services.AddScoped<ClassificationService>();
builder.Services.AddScoped<DashboardService>();
builder.Services.AddScoped<CalendarService>();
builder.Services.AddScoped<DemoSessionMaintenanceService>();
builder.Services.AddScoped<IPhotoStorageService, PhotoStorageService>();
builder.Services.AddScoped<PcdartImportService>();
builder.Services.AddScoped<HerdDataImportService>();
builder.Services.AddSingleton<HerdDataAdminAccess>();
builder.Services.AddSingleton<SaleCatalogStorageService>();
builder.Services.AddScoped<PaperRecordImportService>();
builder.Services.AddScoped<NaabSireCatalogService>();
builder.Services.AddSingleton<DatabaseInitializationState>();

// Swagger
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// CORS
const string CorsPolicyName = "Frontend";

builder.Services.AddCors(options =>
{
    options.AddPolicy(CorsPolicyName, policy =>
    {
        policy
            .WithOrigins(
                "http://localhost:5173",
                "http://localhost:5174",
                "http://localhost:5175",
                "https://ashy-sand-0956e200f.azurestaticapps.net",
                "https://ashy-sand-0956e200f.7.azurestaticapps.net",
                "https://delightful-sky-0c402ac0f.azurestaticapps.net",
                "https://delightful-sky-0c402ac0f.7.azurestaticapps.net",
                "https://ventureagmarketing.com",
                "https://www.ventureagmarketing.com"
            )
            .AllowAnyHeader()
            .AllowAnyMethod();
    });
});

var app = builder.Build();

app.UseHttpsRedirection();

app.UseCors(CorsPolicyName);
app.UseStaticFiles();

app.Use(async (httpContext, next) =>
{
    var isFileBackedWebsiteCatalog = httpContext.Request.Path.StartsWithSegments("/api/SaleCatalog");
    var isAccessKeyCheck = httpContext.Request.Path.StartsWithSegments("/api/HerdData/unlock");
    if (httpContext.Request.Path.StartsWithSegments("/api")
        && !isFileBackedWebsiteCatalog
        && !isAccessKeyCheck
        && !HttpMethods.IsOptions(httpContext.Request.Method)
        && !httpContext.RequestServices
            .GetRequiredService<DatabaseInitializationState>()
            .IsReady)
    {
        httpContext.Response.StatusCode =
            StatusCodes.Status503ServiceUnavailable;
        await httpContext.Response.WriteAsJsonAsync(
            new
            {
                message =
                    "The herd database is waking up. Please try again shortly."
            },
            httpContext.RequestAborted);
        return;
    }

    await next();
});

if (isDemoMode)
{
    app.Use(async (httpContext, next) =>
    {
        if (httpContext.Request.Path.StartsWithSegments("/api")
            && !HttpMethods.IsOptions(httpContext.Request.Method))
        {
            var maintenance = httpContext.RequestServices
                .GetRequiredService<DemoSessionMaintenanceService>();
            await maintenance.TouchAsync(httpContext.RequestAborted);
        }

        await next();
    });
}

app.UseSwagger();
app.UseSwaggerUI();

app.MapControllers();
app.MapGet("/api/SaleCatalog", async (SaleCatalogStorageService storage, CancellationToken ct) =>
    Results.Ok(await storage.ReadAsync(ct)));
app.MapPut("/api/SaleCatalog", async (
    HttpRequest request,
    SaleCatalogDocument catalog,
    SaleCatalogStorageService storage,
    HerdDataAdminAccess admin,
    CancellationToken ct) =>
{
    if (!admin.IsAuthorized(request)) return Results.Unauthorized();
    if (string.IsNullOrWhiteSpace(catalog.SaleName)) return Results.BadRequest("Sale name is required.");
    catalog.UpdatedAt = DateTime.UtcNow;
    await storage.WriteAsync(catalog, ct);
    return Results.Ok(catalog);
});
app.MapPost("/api/SaleCatalog/photo", async (
    HttpRequest request,
    IFormFile file,
    SaleCatalogStorageService storage,
    HerdDataAdminAccess admin,
    CancellationToken ct) =>
{
    if (!admin.IsAuthorized(request)) return Results.Unauthorized();
    if (file is null || file.Length == 0) return Results.BadRequest("Choose a photo to upload.");
    try
    {
        var fileName = await storage.WritePhotoAsync(file, ct);
        var url = $"{request.Scheme}://{request.Host}/api/SaleCatalog/photo/{Uri.EscapeDataString(fileName)}";
        return Results.Ok(new { url });
    }
    catch (InvalidDataException exception)
    {
        return Results.BadRequest(exception.Message);
    }
    catch (InvalidOperationException exception)
    {
        return Results.Problem(exception.Message, statusCode: StatusCodes.Status503ServiceUnavailable);
    }
}).DisableAntiforgery();
app.MapGet("/api/SaleCatalog/photo/{fileName}", (string fileName, SaleCatalogStorageService storage) =>
{
    var photo = storage.FindPhoto(fileName);
    return photo is null
        ? Results.NotFound()
        : Results.File(photo.Value.Path, photo.Value.ContentType, enableRangeProcessing: true);
});
app.MapGet(
    "/health/live",
    () => Results.Ok(new { status = "healthy" }));
app.MapGet(
    "/health/ready",
    async (
        ApplicationDbContext context,
        DatabaseInitializationState initializationState,
        CancellationToken cancellationToken) =>
    {
        if (!initializationState.IsReady)
        {
            return Results.StatusCode(
                StatusCodes.Status503ServiceUnavailable);
        }

        var canConnect = await context.Database
            .CanConnectAsync(cancellationToken);

        return canConnect
            ? Results.Ok(new { status = "ready" })
            : Results.StatusCode(
                StatusCodes.Status503ServiceUnavailable);
    });

_ = Task.Run(() => InitializeDatabaseInBackgroundAsync(app, isDemoMode));

app.Run();

static async Task InitializeDatabaseInBackgroundAsync(
    WebApplication app,
    bool isDemoMode)
{
    var stopping = app.Lifetime.ApplicationStopping;

    while (!stopping.IsCancellationRequested)
    {
        try
        {
            using (var readinessScope = app.Services.CreateScope())
            {
                var readinessContext = readinessScope.ServiceProvider
                    .GetRequiredService<ApplicationDbContext>();
                if (!await readinessContext.Database
                        .CanConnectAsync(stopping))
                {
                    throw new InvalidOperationException(
                        "The herd database is not accepting connections.");
                }
            }

            var initializationState = app.Services
                .GetRequiredService<DatabaseInitializationState>();

            // Production can safely serve as soon as SQL is reachable while
            // compatibility checks finish in background. Demo mode cannot,
            // because session-scoped filters depend on schema that must exist
            // before API requests are handled.
            if (!isDemoMode)
            {
                initializationState.MarkReady();
            }

            await EnsureEmbryoRecordsReadyAsync(app);
            await InitializeDatabaseAsync(app, isDemoMode);

            if (isDemoMode)
            {
                initializationState.MarkReady();
            }

            app.Logger.LogInformation(
                "Database initialization completed; API data routes are ready.");
            return;
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            app.Logger.LogError(
                exception,
                "Database initialization failed. The API remains live but not ready; retrying in 5 seconds.");

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
                return;
            }
        }
    }
}

static async Task EnsureEmbryoRecordsReadyAsync(WebApplication app)
{
    using var scope = app.Services.CreateScope();
    var context = scope.ServiceProvider
        .GetRequiredService<ApplicationDbContext>();

    await context.Database.ExecuteSqlRawAsync(
        @"IF OBJECT_ID(N'dbo.EmbryoRecords', N'U') IS NOT NULL
          BEGIN
                        IF COL_LENGTH(N'dbo.EmbryoRecords', N'Mating') IS NULL
                            ALTER TABLE [dbo].[EmbryoRecords]
                                ADD [Mating] NVARCHAR(400) NULL;

            IF COL_LENGTH(N'dbo.EmbryoRecords', N'BreedingEventId') IS NULL
              ALTER TABLE [dbo].[EmbryoRecords]
                ADD [BreedingEventId] INT NULL;

            IF COL_LENGTH(N'dbo.EmbryoRecords', N'DonorAnimalId') IS NULL
              ALTER TABLE [dbo].[EmbryoRecords]
                ADD [DonorAnimalId] INT NULL;

            IF COL_LENGTH(N'dbo.EmbryoRecords', N'GroupName') IS NULL
              ALTER TABLE [dbo].[EmbryoRecords]
                ADD [GroupName] NVARCHAR(200) NULL;

                        UPDATE [dbo].[EmbryoRecords]
                             SET [GroupName] = LEFT(
                                     COALESCE(
                                             NULLIF(LTRIM(RTRIM([GroupName])), N''),
                                             NULLIF(LTRIM(RTRIM([Mating])), N''),
                                             NULLIF(
                                                     LTRIM(RTRIM(
                                                             COALESCE(NULLIF(LTRIM(RTRIM([Donor])), N''), N'Unknown dam')
                                                             + N' x '
                                                             + COALESCE(NULLIF(LTRIM(RTRIM([Sire])), N''), N'Unknown sire'))),
                                                     N'')
                                     ),
                                     200)
                         WHERE NULLIF(LTRIM(RTRIM([GroupName])), N'') IS NULL;

            IF COL_LENGTH(N'dbo.EmbryoRecords', N'DemoSessionId') IS NULL
              ALTER TABLE [dbo].[EmbryoRecords]
                ADD [DemoSessionId] NVARCHAR(64) NULL;

            IF NOT EXISTS (
              SELECT 1 FROM sys.indexes
              WHERE [name] = N'IX_EmbryoRecords_DemoSessionId'
                AND [object_id] = OBJECT_ID(N'dbo.EmbryoRecords'))
              CREATE INDEX [IX_EmbryoRecords_DemoSessionId]
                ON [dbo].[EmbryoRecords]([DemoSessionId]);
          END");
}

static async Task InitializeDatabaseAsync(
    WebApplication app,
    bool isDemoMode)
{
    using var scope = app.Services.CreateScope();
    var services = scope.ServiceProvider;
    var context = services.GetRequiredService<ApplicationDbContext>();

    // Session tables, columns, and indexes belong only to the shared demo
    // database. Production records intentionally have no demo session and must
    // never wait on demo schema maintenance during application startup.
    if (isDemoMode)
    {
        await EnsureDemoSessionSchemaAsync(context);
    }

    static async Task EnsureAnimalColumnAsync(
        ApplicationDbContext context,
        string columnName,
        string columnDefinition)
    {
        await context.Database.ExecuteSqlRawAsync(
            "IF OBJECT_ID(N'dbo.Animals', N'U') IS NOT NULL " +
            "AND COL_LENGTH(N'dbo.Animals', N'" + columnName + "') IS NULL " +
            "BEGIN " +
            "ALTER TABLE [Animals] ADD [" + columnName + "] " + columnDefinition + "; " +
            "END");
    }

    static async Task EnsureDemoSessionSchemaAsync(
        ApplicationDbContext context)
    {
        await context.Database.ExecuteSqlRawAsync(
            @"IF OBJECT_ID(N'dbo.DemoSessions', N'U') IS NULL
              BEGIN
                CREATE TABLE [dbo].[DemoSessions](
                  [DemoSessionId] NVARCHAR(64) NOT NULL,
                  [CreatedAt] DATETIME2 NOT NULL,
                  [LastSeenAt] DATETIME2 NOT NULL,
                  CONSTRAINT [PK_DemoSessions] PRIMARY KEY ([DemoSessionId])
                );
                CREATE INDEX [IX_DemoSessions_LastSeenAt]
                  ON [dbo].[DemoSessions]([LastSeenAt]);
              END");

        var tables = new[]
        {
            "Animals",
            "HeatEvents",
            "BreedingEvents",
            "CalvingEvents",
            "DryOffEvents",
            "AnimalNotes",
            "ClassificationRecords",
            "LutalyseEvents",
            "AnimalPhotos",
            "AppearanceSettings",
            "EmbryoRecords",
            "ShowAchievements"
        };

        foreach (var table in tables)
        {
            await context.Database.ExecuteSqlRawAsync(
                $@"IF OBJECT_ID(N'dbo.{table}', N'U') IS NOT NULL
                   AND COL_LENGTH(N'dbo.{table}', N'DemoSessionId') IS NULL
                   BEGIN
                     ALTER TABLE [dbo].[{table}]
                       ADD [DemoSessionId] NVARCHAR(64) NULL;
                     CREATE INDEX [IX_{table}_DemoSessionId]
                       ON [dbo].[{table}]([DemoSessionId]);
                   END");
        }

        await context.Database.ExecuteSqlRawAsync(
                @"IF OBJECT_ID(N'dbo.Animals', N'U') IS NOT NULL
              BEGIN
                IF EXISTS (
                  SELECT 1 FROM sys.indexes
                  WHERE [name] = N'IX_Animals_RegistrationNumber'
                    AND [object_id] = OBJECT_ID(N'dbo.Animals'))
                  DROP INDEX [IX_Animals_RegistrationNumber] ON [dbo].[Animals];

                IF NOT EXISTS (
                  SELECT 1 FROM sys.indexes
                  WHERE [name] = N'IX_Animals_DemoSessionId_RegistrationNumber'
                    AND [object_id] = OBJECT_ID(N'dbo.Animals'))
                  CREATE UNIQUE INDEX
                    [IX_Animals_DemoSessionId_RegistrationNumber]
                    ON [dbo].[Animals]([DemoSessionId], [RegistrationNumber])
                    WHERE [RegistrationNumber] IS NOT NULL;
              END");
    }

    try
    {
        await context.Database.ExecuteSqlRawAsync(
            "IF OBJECT_ID(N'CalvingEvents', N'U') IS NOT NULL " +
            "AND EXISTS (SELECT 1 FROM sys.check_constraints WHERE parent_object_id = OBJECT_ID(N'dbo.CalvingEvents') AND name = N'CK_CalvingEvents_NumberOfCalves') " +
            "BEGIN " +
            "ALTER TABLE [CalvingEvents] DROP CONSTRAINT [CK_CalvingEvents_NumberOfCalves]; " +
            "END");

        await context.Database.ExecuteSqlRawAsync(
            "IF OBJECT_ID(N'CalvingEvents', N'U') IS NOT NULL " +
            "BEGIN " +
            "IF COL_LENGTH(N'dbo.CalvingEvents', N'NumberOfCalves') IS NULL " +
            "BEGIN " +
            "ALTER TABLE [CalvingEvents] ADD [NumberOfCalves] INT NOT NULL CONSTRAINT [DF_CalvingEvents_NumberOfCalves] DEFAULT 1; " +
            "END " +
            "END");

        await context.Database.ExecuteSqlRawAsync(
            "IF OBJECT_ID(N'CalvingEvents', N'U') IS NOT NULL " +
            "AND COL_LENGTH(N'dbo.CalvingEvents', N'NumberOfCalves') IS NOT NULL " +
            "BEGIN " +
            "UPDATE [CalvingEvents] SET [NumberOfCalves] = 1 WHERE [NumberOfCalves] < 1; " +
            "END");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Calving data repair warning: {ex.Message}");
    }

    try
    {
        var animalColumns = new[]
        {
            ("CreatedAt", "DATETIME2 NOT NULL CONSTRAINT [DF_Animals_CreatedAt] DEFAULT SYSUTCDATETIME()"),
            ("CreatedBy", "NVARCHAR(200) NULL"),
            ("CurrentLactation", "INT NULL"),
            ("DeceasedDate", "DATETIME2 NULL"),
            ("DeceasedNotes", "NVARCHAR(2000) NULL"),
            ("IsFavorite", "BIT NOT NULL CONSTRAINT [DF_Animals_IsFavorite] DEFAULT 0"),
            ("HerdLocation", "INT NOT NULL CONSTRAINT [DF_Animals_HerdLocation] DEFAULT 0"),
            ("ProfilePictureUrl", "NVARCHAR(1000) NULL"),
            ("SoldDate", "DATETIME2 NULL"),
            ("SoldNotes", "NVARCHAR(2000) NULL"),
            ("UpdatedAt", "DATETIME2 NOT NULL CONSTRAINT [DF_Animals_UpdatedAt] DEFAULT SYSUTCDATETIME()"),
            ("UpdatedBy", "NVARCHAR(200) NULL")
        };

        foreach (var (columnName, columnDefinition) in animalColumns)
        {
            try
            {
                await EnsureAnimalColumnAsync(context, columnName, columnDefinition);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Animal schema repair warning for {columnName}: {ex.Message}");
            }
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Animal schema repair warning: {ex.Message}");
    }

    try
    {
        var heatEventColumns = new[]
        {
            ("HasEmbryoTransfer", "BIT NOT NULL CONSTRAINT [DF_HeatEvents_HasEmbryoTransfer] DEFAULT 0"),
            ("EmbryoImplantDate", "DATETIME2 NULL")
        };

        foreach (var (columnName, columnDefinition) in heatEventColumns)
        {
            try
            {
                await context.Database.ExecuteSqlRawAsync(
                    "IF OBJECT_ID(N'dbo.HeatEvents', N'U') IS NOT NULL " +
                    "AND COL_LENGTH(N'dbo.HeatEvents', N'" + columnName + "') IS NULL " +
                    "BEGIN " +
                    "ALTER TABLE [HeatEvents] ADD [" + columnName + "] " + columnDefinition + "; " +
                    "END");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"HeatEvent schema repair warning for {columnName}: {ex.Message}");
            }
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"HeatEvent schema repair warning: {ex.Message}");
    }

    try
    {
        await context.Database.MigrateAsync();
        Console.WriteLine("Database migrations applied successfully.");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Database migration warning: {ex.Message}");
    }

    // Some early production databases recorded the nullable breeding-date
    // migration without changing the physical columns. Open/failed services
    // must be able to clear projected due dates without losing their history.
    try
    {
        foreach (var columnName in new[]
                 {
                     "ExpectedDueDate",
                     "PregnancyCheckDueDate",
                     "RecommendedDryOffDate",
                     "CloseUpDate"
                 })
        {
            await context.Database.ExecuteSqlRawAsync(
                $@"IF OBJECT_ID(N'dbo.BreedingEvents', N'U') IS NOT NULL
                   AND EXISTS (
                     SELECT 1
                     FROM sys.columns
                     WHERE [object_id] = OBJECT_ID(N'dbo.BreedingEvents')
                       AND [name] = N'{columnName}'
                       AND [is_nullable] = 0)
                   ALTER TABLE [dbo].[BreedingEvents]
                     ALTER COLUMN [{columnName}] DATETIME2 NULL;");
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Breeding date nullability repair warning: {ex.Message}");
    }

    // Older production databases can contain legacy schema changes that stop
    // EF before it reaches the herd-data migration. Keep this feature's three
    // tables independently idempotent, then record this migration only after
    // the complete schema is present.
    await EnsureHerdDataAnalyticsSchemaAsync(context);

    // Do not rewrite demo sessions or historical services. The repair is
    // idempotent and will be retried by background initialization on failure.
    if (!isDemoMode)
    {
        var repaired = await LegacyGestationDateRepair.RepairAsync(context);
        app.Logger.LogInformation(
            "Gestation date repair corrected {BreedingCount} current breeding records.",
            repaired);
    }

    // ── ShowAchievements table ────────────────────────────────────────────────
    try
    {
        await context.Database.ExecuteSqlRawAsync(
            @"IF OBJECT_ID(N'dbo.ShowAchievements', N'U') IS NULL
              BEGIN
                CREATE TABLE [ShowAchievements] (
                    [ShowAchievementId] INT NOT NULL IDENTITY(1,1) PRIMARY KEY,
                    [AnimalId]          INT NOT NULL,
                    [ShowName]          NVARCHAR(400) NULL,
                    [ShowDate]          DATE NULL,
                    [Bagged]            NVARCHAR(500) NULL,
                    [Placed]            NVARCHAR(500) NULL,
                    [Notes]             NVARCHAR(2000) NULL,
                    [CreatedBy]         NVARCHAR(200) NULL,
                    [UpdatedBy]         NVARCHAR(200) NULL,
                    [CreatedAt]         DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
                    [UpdatedAt]         DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
                    CONSTRAINT [FK_ShowAchievements_Animals]
                        FOREIGN KEY ([AnimalId]) REFERENCES [Animals]([AnimalId])
                        ON DELETE CASCADE
                );
                CREATE INDEX [IX_ShowAchievements_AnimalId]  ON [ShowAchievements]([AnimalId]);
                CREATE INDEX [IX_ShowAchievements_ShowDate]  ON [ShowAchievements]([ShowDate]);
              END");
        Console.WriteLine("ShowAchievements table ensured.");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"ShowAchievements table warning: {ex.Message}");
    }

    try
    {
        await context.Database.ExecuteSqlRawAsync(@"
            IF OBJECT_ID(N'dbo.SharedBaggingSchedules', N'U') IS NULL
            BEGIN
                CREATE TABLE [SharedBaggingSchedules] (
                    [SharedBaggingScheduleId] INT IDENTITY(1,1) NOT NULL CONSTRAINT [PK_SharedBaggingSchedules] PRIMARY KEY,
                    [PublicToken] NVARCHAR(64) NOT NULL,
                    [ShowName] NVARCHAR(200) NOT NULL,
                    [ShowDate] DATE NOT NULL,
                    [ScheduleJson] NVARCHAR(MAX) NOT NULL,
                    [IsActive] BIT NOT NULL CONSTRAINT [DF_SharedBaggingSchedules_IsActive] DEFAULT 1,
                    [CreatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_SharedBaggingSchedules_CreatedAt] DEFAULT SYSUTCDATETIME(),
                    [UpdatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_SharedBaggingSchedules_UpdatedAt] DEFAULT SYSUTCDATETIME()
                );
                CREATE UNIQUE INDEX [IX_SharedBaggingSchedules_PublicToken] ON [SharedBaggingSchedules]([PublicToken]);
            END");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Bagging schedule table warning: {ex.Message}");
    }
    // ── EmbryoRecords table ───────────────────────────────────────────────────
    try
    {
        await context.Database.ExecuteSqlRawAsync(
            @"IF OBJECT_ID(N'dbo.EmbryoRecords', N'U') IS NULL
              BEGIN
                CREATE TABLE [EmbryoRecords] (
                    [EmbryoRecordId]        INT NOT NULL IDENTITY(1,1) PRIMARY KEY,
                    [Code]                  NVARCHAR(200) NULL,
                    [Sire]                  NVARCHAR(200) NULL,
                    [Donor]                 NVARCHAR(200) NULL,
                    [Mating]                NVARCHAR(400) NULL,
                    [DonorAnimalId]         INT NULL,
                    [Grade]                 NVARCHAR(100) NULL,
                    [GroupName]             NVARCHAR(200) NULL,
                    [Status]                INT NOT NULL DEFAULT 0,
                    [RecipientAnimalId]     INT NULL,
                    [ImplantDate]           DATE NULL,
                    [BreedingEventId]       INT NULL,
                    [LinkedBreedingNote]    NVARCHAR(500) NULL,
                    [FailureNotes]          NVARCHAR(2000) NULL,
                    [Notes]                 NVARCHAR(2000) NULL,
                    [CollectionLocation]    NVARCHAR(200) NULL,
                    [StorageLocation]       NVARCHAR(200) NULL,
                    [CreatedBy]             NVARCHAR(200) NULL,
                    [UpdatedBy]             NVARCHAR(200) NULL,
                    [DemoSessionId]         NVARCHAR(64) NULL,
                    [CreatedAt]             DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
                    [UpdatedAt]             DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
                    CONSTRAINT [FK_EmbryoRecords_Animals]
                        FOREIGN KEY ([RecipientAnimalId]) REFERENCES [Animals]([AnimalId])
                        ON DELETE SET NULL,
                    CONSTRAINT [FK_EmbryoRecords_DonorAnimals]
                        FOREIGN KEY ([DonorAnimalId]) REFERENCES [Animals]([AnimalId]),
                    CONSTRAINT [FK_EmbryoRecords_BreedingEvents]
                        FOREIGN KEY ([BreedingEventId]) REFERENCES [BreedingEvents]([BreedingEventId])
                        ON DELETE SET NULL
                );
                CREATE INDEX [IX_EmbryoRecords_Status]              ON [EmbryoRecords]([Status]);
                CREATE INDEX [IX_EmbryoRecords_RecipientAnimalId]   ON [EmbryoRecords]([RecipientAnimalId]);
                CREATE INDEX [IX_EmbryoRecords_DonorAnimalId]       ON [EmbryoRecords]([DonorAnimalId]);
                CREATE INDEX [IX_EmbryoRecords_DemoSessionId]       ON [EmbryoRecords]([DemoSessionId]);
                CREATE UNIQUE INDEX [IX_EmbryoRecords_BreedingEventId]
                    ON [EmbryoRecords]([BreedingEventId])
                    WHERE [BreedingEventId] IS NOT NULL;
              END

              IF OBJECT_ID(N'dbo.EmbryoRecords', N'U') IS NOT NULL
                 AND COL_LENGTH(N'dbo.EmbryoRecords', N'BreedingEventId') IS NULL
              BEGIN
                ALTER TABLE [EmbryoRecords] ADD [BreedingEventId] INT NULL;
              END

              IF OBJECT_ID(N'dbo.EmbryoRecords', N'U') IS NOT NULL
                 AND COL_LENGTH(N'dbo.EmbryoRecords', N'DonorAnimalId') IS NULL
              BEGIN
                ALTER TABLE [EmbryoRecords] ADD [DonorAnimalId] INT NULL;
              END

              IF OBJECT_ID(N'dbo.EmbryoRecords', N'U') IS NOT NULL
                 AND COL_LENGTH(N'dbo.EmbryoRecords', N'GroupName') IS NULL
              BEGIN
                ALTER TABLE [EmbryoRecords] ADD [GroupName] NVARCHAR(200) NULL;
              END

              IF OBJECT_ID(N'dbo.EmbryoRecords', N'U') IS NOT NULL
                 AND NOT EXISTS (
                   SELECT 1 FROM sys.foreign_keys
                   WHERE [name] = N'FK_EmbryoRecords_DonorAnimals')
              BEGIN
                ALTER TABLE [EmbryoRecords]
                  ADD CONSTRAINT [FK_EmbryoRecords_DonorAnimals]
                  FOREIGN KEY ([DonorAnimalId])
                  REFERENCES [Animals]([AnimalId]);
              END

              IF OBJECT_ID(N'dbo.EmbryoRecords', N'U') IS NOT NULL
                 AND NOT EXISTS (
                   SELECT 1 FROM sys.indexes
                   WHERE [name] = N'IX_EmbryoRecords_DonorAnimalId'
                     AND [object_id] = OBJECT_ID(N'dbo.EmbryoRecords'))
              BEGIN
                CREATE INDEX [IX_EmbryoRecords_DonorAnimalId]
                  ON [EmbryoRecords]([DonorAnimalId]);
              END

              IF OBJECT_ID(N'dbo.EmbryoRecords', N'U') IS NOT NULL
                 AND NOT EXISTS (
                   SELECT 1 FROM sys.foreign_keys
                   WHERE [name] = N'FK_EmbryoRecords_BreedingEvents')
              BEGIN
                ALTER TABLE [EmbryoRecords]
                  ADD CONSTRAINT [FK_EmbryoRecords_BreedingEvents]
                  FOREIGN KEY ([BreedingEventId])
                  REFERENCES [BreedingEvents]([BreedingEventId])
                  ON DELETE SET NULL;
              END

              IF OBJECT_ID(N'dbo.EmbryoRecords', N'U') IS NOT NULL
                 AND NOT EXISTS (
                   SELECT 1 FROM sys.indexes
                   WHERE [name] = N'IX_EmbryoRecords_BreedingEventId'
                     AND [object_id] = OBJECT_ID(N'dbo.EmbryoRecords'))
              BEGIN
                CREATE UNIQUE INDEX [IX_EmbryoRecords_BreedingEventId]
                  ON [EmbryoRecords]([BreedingEventId])
                  WHERE [BreedingEventId] IS NOT NULL;
              END");
        Console.WriteLine("EmbryoRecords table ensured.");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"EmbryoRecords table warning: {ex.Message}");
    }

    try
    {
        // Ensure LutalyseEvents table exists and has all required columns
        await context.Database.ExecuteSqlRawAsync(
            @"IF OBJECT_ID(N'dbo.LutalyseEvents', N'U') IS NOT NULL
              BEGIN
                IF COL_LENGTH(N'dbo.LutalyseEvents', N'UpdatedBy') IS NULL
                  ALTER TABLE [LutalyseEvents] ADD [UpdatedBy] NVARCHAR(200) NULL;
              END");

        Console.WriteLine("LutalyseEvents table columns ensured.");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"LutalyseEvents table warning: {ex.Message}");
    }

    try
    {
        // Ensure LutalyseEvents table exists (create if not exists)
        await context.Database.ExecuteSqlRawAsync(
            @"IF OBJECT_ID(N'dbo.LutalyseEvents', N'U') IS NULL
              BEGIN
                CREATE TABLE [LutalyseEvents] (
                    [LutalyseEventId] INT NOT NULL IDENTITY(1,1) PRIMARY KEY,
                    [AnimalId] INT NOT NULL,
                    [AdministrationDate] DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
                    [ExpectedHeatWatchStart] DATETIME2 NOT NULL,
                    [ExpectedHeatWatchEnd] DATETIME2 NOT NULL,
                    [HeatObserved] BIT NOT NULL DEFAULT 0,
                    [HeatObservedDate] DATETIME2 NULL,
                    [ResultingHeatEventId] INT NULL,
                    [Notes] NVARCHAR(2000) NULL,
                    [CreatedBy] NVARCHAR(200) NULL,
                    [CreatedAt] DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
                    [UpdatedAt] DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
                    [UpdatedBy] NVARCHAR(200) NULL,
                    CONSTRAINT [FK_LutalyseEvents_Animals] FOREIGN KEY ([AnimalId]) 
                        REFERENCES [Animals]([AnimalId]) ON DELETE CASCADE
                );
                
                CREATE INDEX [IX_LutalyseEvents_AnimalId] ON [LutalyseEvents]([AnimalId]);
                CREATE INDEX [IX_LutalyseEvents_AdministrationDate] ON [LutalyseEvents]([AdministrationDate]);
              END");

        Console.WriteLine("LutalyseEvents table created if needed.");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"LutalyseEvents table creation warning: {ex.Message}");
    }

    try
    {
        // Ensure HeatEvents table has all required columns
        await context.Database.ExecuteSqlRawAsync(
            @"IF OBJECT_ID(N'dbo.HeatEvents', N'U') IS NOT NULL
              BEGIN
                IF COL_LENGTH(N'dbo.HeatEvents', N'HeatStrength') IS NULL
                  ALTER TABLE [HeatEvents] ADD [HeatStrength] INT NOT NULL CONSTRAINT [DF_HeatEvents_HeatStrength] DEFAULT 0;
                
                IF COL_LENGTH(N'dbo.HeatEvents', N'StandingHeat') IS NULL
                  ALTER TABLE [HeatEvents] ADD [StandingHeat] BIT NOT NULL CONSTRAINT [DF_HeatEvents_StandingHeat] DEFAULT 0;
                
                IF COL_LENGTH(N'dbo.HeatEvents', N'ExpectedNextHeatStart') IS NULL
                  ALTER TABLE [HeatEvents] ADD [ExpectedNextHeatStart] DATETIME2 NULL;
                
                IF COL_LENGTH(N'dbo.HeatEvents', N'ExpectedNextHeatEnd') IS NULL
                  ALTER TABLE [HeatEvents] ADD [ExpectedNextHeatEnd] DATETIME2 NULL;
                
                IF COL_LENGTH(N'dbo.HeatEvents', N'CreatedAt') IS NULL
                  ALTER TABLE [HeatEvents] ADD [CreatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_HeatEvents_CreatedAt] DEFAULT SYSUTCDATETIME();
                
                IF COL_LENGTH(N'dbo.HeatEvents', N'UpdatedAt') IS NULL
                  ALTER TABLE [HeatEvents] ADD [UpdatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_HeatEvents_UpdatedAt] DEFAULT SYSUTCDATETIME();
                
                IF COL_LENGTH(N'dbo.HeatEvents', N'UpdatedBy') IS NULL
                  ALTER TABLE [HeatEvents] ADD [UpdatedBy] NVARCHAR(200) NULL;
              END");

        Console.WriteLine("HeatEvents table columns ensured.");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"HeatEvents table warning: {ex.Message}");
    }

    try
    {
        // Ensure BreedingEvents table has all required columns
        await context.Database.ExecuteSqlRawAsync(
            @"IF OBJECT_ID(N'dbo.BreedingEvents', N'U') IS NOT NULL
              BEGIN
                IF COL_LENGTH(N'dbo.BreedingEvents', N'CreatedAt') IS NULL
                  ALTER TABLE [BreedingEvents] ADD [CreatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_BreedingEvents_CreatedAt] DEFAULT SYSUTCDATETIME();
                
                IF COL_LENGTH(N'dbo.BreedingEvents', N'UpdatedAt') IS NULL
                  ALTER TABLE [BreedingEvents] ADD [UpdatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_BreedingEvents_UpdatedAt] DEFAULT SYSUTCDATETIME();
                
                IF COL_LENGTH(N'dbo.BreedingEvents', N'UpdatedBy') IS NULL
                  ALTER TABLE [BreedingEvents] ADD [UpdatedBy] NVARCHAR(200) NULL;
                
                IF COL_LENGTH(N'dbo.BreedingEvents', N'CloseUpDate') IS NULL
                  ALTER TABLE [BreedingEvents] ADD [CloseUpDate] DATETIME2 NULL;
                
                IF COL_LENGTH(N'dbo.BreedingEvents', N'RecommendedDryOffDate') IS NULL
                  ALTER TABLE [BreedingEvents] ADD [RecommendedDryOffDate] DATETIME2 NULL;
                
                IF COL_LENGTH(N'dbo.BreedingEvents', N'PregnancyCheckDate') IS NULL
                  ALTER TABLE [BreedingEvents] ADD [PregnancyCheckDate] DATETIME2 NULL;
                
                IF COL_LENGTH(N'dbo.BreedingEvents', N'Technician') IS NULL
                  ALTER TABLE [BreedingEvents] ADD [Technician] NVARCHAR(200) NULL;
              END");

        Console.WriteLine("BreedingEvents table columns ensured.");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"BreedingEvents table warning: {ex.Message}");
    }

    try
    {
        // Ensure CalvingEvents table has all required columns
        await context.Database.ExecuteSqlRawAsync(
            @"IF OBJECT_ID(N'dbo.CalvingEvents', N'U') IS NOT NULL
              BEGIN
                IF COL_LENGTH(N'dbo.CalvingEvents', N'CreatedAt') IS NULL
                  ALTER TABLE [CalvingEvents] ADD [CreatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_CalvingEvents_CreatedAt] DEFAULT SYSUTCDATETIME();
                
                IF COL_LENGTH(N'dbo.CalvingEvents', N'UpdatedAt') IS NULL
                  ALTER TABLE [CalvingEvents] ADD [UpdatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_CalvingEvents_UpdatedAt] DEFAULT SYSUTCDATETIME();
                
                IF COL_LENGTH(N'dbo.CalvingEvents', N'UpdatedBy') IS NULL
                  ALTER TABLE [CalvingEvents] ADD [UpdatedBy] NVARCHAR(200) NULL;
                
                IF COL_LENGTH(N'dbo.CalvingEvents', N'CalfRegistrationNumber') IS NULL
                  ALTER TABLE [CalvingEvents] ADD [CalfRegistrationNumber] NVARCHAR(100) NULL;
                
                IF COL_LENGTH(N'dbo.CalvingEvents', N'CalfAnimalId') IS NULL
                  ALTER TABLE [CalvingEvents] ADD [CalfAnimalId] INT NULL;
                
                IF COL_LENGTH(N'dbo.CalvingEvents', N'BirthWeight') IS NULL
                  ALTER TABLE [CalvingEvents] ADD [BirthWeight] DECIMAL(10, 2) NULL;
                
                IF COL_LENGTH(N'dbo.CalvingEvents', N'PictureUrl') IS NULL
                  ALTER TABLE [CalvingEvents] ADD [PictureUrl] NVARCHAR(1000) NULL;
              END");

        Console.WriteLine("CalvingEvents table columns ensured.");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"CalvingEvents table warning: {ex.Message}");
    }

    try
    {
        // Ensure DryOffEvents table has all required columns
        await context.Database.ExecuteSqlRawAsync(
            @"IF OBJECT_ID(N'dbo.DryOffEvents', N'U') IS NOT NULL
              BEGIN
                IF COL_LENGTH(N'dbo.DryOffEvents', N'CreatedAt') IS NULL
                  ALTER TABLE [DryOffEvents] ADD [CreatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_DryOffEvents_CreatedAt] DEFAULT SYSUTCDATETIME();
                
                IF COL_LENGTH(N'dbo.DryOffEvents', N'UpdatedAt') IS NULL
                  ALTER TABLE [DryOffEvents] ADD [UpdatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_DryOffEvents_UpdatedAt] DEFAULT SYSUTCDATETIME();
                
                IF COL_LENGTH(N'dbo.DryOffEvents', N'UpdatedBy') IS NULL
                  ALTER TABLE [DryOffEvents] ADD [UpdatedBy] NVARCHAR(200) NULL;
              END");

        Console.WriteLine("DryOffEvents table columns ensured.");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"DryOffEvents table warning: {ex.Message}");
    }

    try
    {
        // Ensure ClassificationRecords table exists
        await context.Database.ExecuteSqlRawAsync(
            @"IF OBJECT_ID(N'dbo.ClassificationRecords', N'U') IS NULL
              BEGIN
                CREATE TABLE [ClassificationRecords] (
                    [ClassificationRecordId] INT NOT NULL IDENTITY(1,1) PRIMARY KEY,
                    [AnimalId] INT NOT NULL,
                    [ClassificationDate] DATETIME2 NOT NULL,
                    [Score] DECIMAL(5, 2) NOT NULL,
                    [Baa] DECIMAL(7, 2) NULL,
                    [AgeInMonthsAtScoring] INT NOT NULL,
                    [ClassificationLabel] NVARCHAR(50) NULL,
                    [Notes] NVARCHAR(2000) NULL,
                    [CreatedBy] NVARCHAR(200) NULL,
                    [UpdatedBy] NVARCHAR(200) NULL,
                    [CreatedAt] DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
                    [UpdatedAt] DATETIME2 NOT NULL DEFAULT SYSUTCDATETIME(),
                    CONSTRAINT [FK_ClassificationRecords_Animals] FOREIGN KEY ([AnimalId]) 
                        REFERENCES [Animals]([AnimalId]) ON DELETE CASCADE,
                    CONSTRAINT [CK_ClassificationRecords_AgeInMonths] CHECK ([AgeInMonthsAtScoring] >= 0),
                    CONSTRAINT [CK_ClassificationRecords_Score] CHECK ([Score] >= 0)
                );
                
                CREATE INDEX [IX_ClassificationRecords_AnimalId] ON [ClassificationRecords]([AnimalId]);
              END");

        Console.WriteLine("ClassificationRecords table ensured.");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"ClassificationRecords table warning: {ex.Message}");
    }

    try
    {
        // Ensure AnimalNotes table has all required columns
        await context.Database.ExecuteSqlRawAsync(
            @"IF OBJECT_ID(N'dbo.AnimalNotes', N'U') IS NOT NULL
              BEGIN
                IF COL_LENGTH(N'dbo.AnimalNotes', N'CreatedAt') IS NULL
                  ALTER TABLE [AnimalNotes] ADD [CreatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_AnimalNotes_CreatedAt] DEFAULT SYSUTCDATETIME();
                
                IF COL_LENGTH(N'dbo.AnimalNotes', N'UpdatedAt') IS NULL
                  ALTER TABLE [AnimalNotes] ADD [UpdatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_AnimalNotes_UpdatedAt] DEFAULT SYSUTCDATETIME();
                
                IF COL_LENGTH(N'dbo.AnimalNotes', N'UpdatedBy') IS NULL
                  ALTER TABLE [AnimalNotes] ADD [UpdatedBy] NVARCHAR(200) NULL;

                IF COL_LENGTH(N'dbo.AnimalNotes', N'NoteType') IS NULL
                  ALTER TABLE [AnimalNotes] ADD [NoteType] INT NOT NULL CONSTRAINT [DF_AnimalNotes_NoteType] DEFAULT 0;
              END");

        Console.WriteLine("AnimalNotes table columns ensured.");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"AnimalNotes table warning: {ex.Message}");
    }

    var seedLocalSampleData =
        app.Environment.IsDevelopment() &&
        app.Configuration.GetValue<bool>(
            "DatabaseInitialization:SeedLocalSampleData");

    if (!seedLocalSampleData)
    {
        return;
    }

    try
    {
        await context.Database.EnsureCreatedAsync();
        Console.WriteLine(
            "Database schema ensured for explicitly enabled local sample data.");
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Database initialization warning: {ex.Message}");
    }

    try
    {
        if (!await context.Animals.AnyAsync())
        {
            var now = DateTime.UtcNow;

            var animals = new List<Animal>
            {
            new()
            {
                BarnName = "Mabel",
                RegisteredName = "Venture Mabel 01",
                RegistrationNumber = "VH-001",
                BirthDate = new DateOnly(2020, 3, 14),
                Sex = AnimalSex.Female,
                AnimalStage = AnimalStage.Milking,
                CurrentLactation = 3,
                AnimalStatus = AnimalStatus.Active,
                Breed = "Holstein",
                IsFavorite = true,
                CreatedAt = now,
                UpdatedAt = now
            },
            new()
            {
                BarnName = "Daisy",
                RegisteredName = "Venture Daisy 02",
                RegistrationNumber = "VH-002",
                BirthDate = new DateOnly(2021, 5, 8),
                Sex = AnimalSex.Female,
                AnimalStage = AnimalStage.Dry,
                CurrentLactation = 2,
                AnimalStatus = AnimalStatus.Active,
                Breed = "Holstein",
                CreatedAt = now,
                UpdatedAt = now
            },
            new()
            {
                BarnName = "Juniper",
                RegisteredName = "Venture Juniper 03",
                RegistrationNumber = "VH-003",
                BirthDate = new DateOnly(2023, 7, 1),
                Sex = AnimalSex.Female,
                AnimalStage = AnimalStage.Heifer,
                AnimalStatus = AnimalStatus.Active,
                Breed = "Jersey",
                CreatedAt = now,
                UpdatedAt = now
            },
            new()
            {
                BarnName = "Pip",
                RegisteredName = "Venture Pip 04",
                RegistrationNumber = "VH-004",
                BirthDate = new DateOnly(2024, 2, 10),
                Sex = AnimalSex.Male,
                AnimalStage = AnimalStage.Bull,
                AnimalStatus = AnimalStatus.Active,
                Breed = "Holstein",
                CreatedAt = now,
                UpdatedAt = now
            },
            new()
            {
                BarnName = "Rory",
                RegisteredName = "Venture Rory 05",
                RegistrationNumber = "VH-005",
                BirthDate = new DateOnly(2024, 8, 20),
                Sex = AnimalSex.Female,
                AnimalStage = AnimalStage.Calf,
                AnimalStatus = AnimalStatus.Active,
                Breed = "Holstein",
                CreatedAt = now,
                UpdatedAt = now
            }
        };

            context.Animals.AddRange(animals);
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Animal initialization warning: {ex.Message}");
    }

    try
    {
        if (!await context.HeatEvents.AnyAsync())
        {
            var animals = await context.Animals.ToListAsync();

            if (animals.Count >= 2)
            {
                context.HeatEvents.AddRange(
                    new HeatEvent
                    {
                        AnimalId = animals[0].AnimalId,
                        HeatDateTime = DateTime.UtcNow.AddDays(-2),
                        Notes = "Observed standing heat this morning.",
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    },
                    new HeatEvent
                    {
                        AnimalId = animals[1].AnimalId,
                        HeatDateTime = DateTime.UtcNow.AddDays(-5),
                        Notes = "Heat detected after morning check.",
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    });
            }
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Heat event initialization warning: {ex.Message}");
    }

    try
    {
        if (!await context.BreedingEvents.AnyAsync())
        {
            var animals = await context.Animals.ToListAsync();

            if (animals.Count >= 2)
            {
                context.BreedingEvents.AddRange(
                    new BreedingEvent
                    {
                        AnimalId = animals[0].AnimalId,
                        BreedingDate = DateTime.UtcNow.AddDays(-20),
                        SireUsed = "Venture Bull 01",
                        BreedingType = BreedingType.Natural,
                        PregnancyStatus = PregnancyStatus.Unconfirmed,
                        PregnancyCheckDueDate = DateTime.UtcNow.AddDays(10),
                        ExpectedDueDate = DateTime.UtcNow.AddDays(-20).AddDays(ReproductiveEventRules.StandardGestationDays),
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    },
                    new BreedingEvent
                    {
                        AnimalId = animals[1].AnimalId,
                        BreedingDate = DateTime.UtcNow.AddDays(-45),
                        SireUsed = "Venture Bull 02",
                        BreedingType = BreedingType.AI,
                        PregnancyStatus = PregnancyStatus.Pregnant,
                        PregnancyCheckDueDate = DateTime.UtcNow.AddDays(-5),
                        ExpectedDueDate = DateTime.UtcNow.AddDays(-45).AddDays(ReproductiveEventRules.StandardGestationDays),
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    });
            }
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Breeding initialization warning: {ex.Message}");
    }

    try
    {
        await context.SaveChangesAsync();
    }
    catch (Exception ex)
    {
        Console.WriteLine($"Database save warning: {ex.Message}");
    }
}

static async Task EnsureHerdDataAnalyticsSchemaAsync(ApplicationDbContext context)
{
    await context.Database.ExecuteSqlRawAsync(
        """
        IF OBJECT_ID(N'dbo.HerdDataImports', N'U') IS NULL
        BEGIN
          CREATE TABLE [dbo].[HerdDataImports](
            [HerdDataImportId] INT IDENTITY(1,1) NOT NULL CONSTRAINT [PK_HerdDataImports] PRIMARY KEY,
            [Source] INT NOT NULL,
            [FileName] NVARCHAR(260) NOT NULL,
            [FileHash] NVARCHAR(64) NOT NULL,
            [ReportDate] DATE NOT NULL,
            [RowsImported] INT NOT NULL,
            [ImportedAt] DATETIME2 NOT NULL
          );
        END;

        IF OBJECT_ID(N'dbo.AnimalIdentityMappings', N'U') IS NULL
        BEGIN
          CREATE TABLE [dbo].[AnimalIdentityMappings](
            [AnimalIdentityMappingId] INT IDENTITY(1,1) NOT NULL CONSTRAINT [PK_AnimalIdentityMappings] PRIMARY KEY,
            [Source] INT NOT NULL,
            [SourceKey] NVARCHAR(120) NOT NULL,
            [SourceLabel] NVARCHAR(200) NOT NULL,
            [AnimalId] INT NOT NULL,
            [ConfirmedAt] DATETIME2 NOT NULL,
            CONSTRAINT [FK_AnimalIdentityMappings_Animals_AnimalId]
              FOREIGN KEY ([AnimalId]) REFERENCES [dbo].[Animals]([AnimalId]) ON DELETE CASCADE
          );
        END;

        IF OBJECT_ID(N'dbo.AnimalDataRecords', N'U') IS NULL
        BEGIN
          CREATE TABLE [dbo].[AnimalDataRecords](
            [AnimalDataRecordId] INT IDENTITY(1,1) NOT NULL CONSTRAINT [PK_AnimalDataRecords] PRIMARY KEY,
            [HerdDataImportId] INT NOT NULL,
            [AnimalId] INT NOT NULL,
            [Source] INT NOT NULL,
            [ReportDate] DATE NOT NULL,
            [SourceAnimalId] NVARCHAR(100) NOT NULL,
            [SourceAnimalName] NVARCHAR(200) NOT NULL,
            [OfficialId] NVARCHAR(100) NULL,
            [DaysInMilk] INT NULL,
            [Milk] DECIMAL(12,3) NULL,
            [FatPercent] DECIMAL(12,3) NULL,
            [ProteinPercent] DECIMAL(12,3) NULL,
            [LastCalvingDate] DATE NULL,
            [Tpi] INT NULL,
            [NetMerit] INT NULL,
            [MilkPta] INT NULL,
            [FatPta] INT NULL,
            [ProteinPta] INT NULL,
            [SomaticCellScore] DECIMAL(12,3) NULL,
            [DaughterPregnancyRate] DECIMAL(12,3) NULL,
            [ProductiveLife] DECIMAL(12,3) NULL,
            [TypeScore] DECIMAL(12,3) NULL,
            [UdderComposite] DECIMAL(12,3) NULL,
            [FeetLegsComposite] DECIMAL(12,3) NULL,
            [RawDataJson] NVARCHAR(MAX) NOT NULL,
            [CreatedAt] DATETIME2 NOT NULL,
            CONSTRAINT [FK_AnimalDataRecords_Animals_AnimalId]
              FOREIGN KEY ([AnimalId]) REFERENCES [dbo].[Animals]([AnimalId]) ON DELETE CASCADE,
            CONSTRAINT [FK_AnimalDataRecords_HerdDataImports_HerdDataImportId]
              FOREIGN KEY ([HerdDataImportId]) REFERENCES [dbo].[HerdDataImports]([HerdDataImportId]) ON DELETE CASCADE
          );
        END;

        IF OBJECT_ID(N'dbo.LifetimeProductionSnapshots', N'U') IS NULL
        BEGIN
          CREATE TABLE [dbo].[LifetimeProductionSnapshots](
            [LifetimeProductionSnapshotId] INT IDENTITY(1,1) NOT NULL CONSTRAINT [PK_LifetimeProductionSnapshots] PRIMARY KEY,
            [AnimalId] INT NOT NULL, [HerdDataImportId] INT NOT NULL, [ReportDate] DATE NOT NULL,
            [LifetimeMilk] DECIMAL(18,2) NULL, [LifetimeFat] DECIMAL(18,2) NULL, [LifetimeProtein] DECIMAL(18,2) NULL,
            [Lactations] INT NULL, [SourceFileName] NVARCHAR(260) NOT NULL, [CreatedAt] DATETIME2 NOT NULL CONSTRAINT [DF_LifetimeProductionSnapshots_CreatedAt] DEFAULT SYSUTCDATETIME(),
            CONSTRAINT [FK_LifetimeProductionSnapshots_Animals_AnimalId] FOREIGN KEY ([AnimalId]) REFERENCES [dbo].[Animals]([AnimalId]) ON DELETE CASCADE,
            CONSTRAINT [FK_LifetimeProductionSnapshots_HerdDataImports_HerdDataImportId] FOREIGN KEY ([HerdDataImportId]) REFERENCES [dbo].[HerdDataImports]([HerdDataImportId]) ON DELETE CASCADE
          );
          CREATE UNIQUE INDEX [IX_LifetimeProductionSnapshots_AnimalId_ReportDate] ON [dbo].[LifetimeProductionSnapshots]([AnimalId],[ReportDate]);
          CREATE INDEX [IX_LifetimeProductionSnapshots_HerdDataImportId] ON [dbo].[LifetimeProductionSnapshots]([HerdDataImportId]);
        END;

        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name]=N'IX_HerdDataImports_FileHash' AND [object_id]=OBJECT_ID(N'dbo.HerdDataImports'))
          CREATE UNIQUE INDEX [IX_HerdDataImports_FileHash] ON [dbo].[HerdDataImports]([FileHash]);
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name]=N'IX_HerdDataImports_Source_ReportDate' AND [object_id]=OBJECT_ID(N'dbo.HerdDataImports'))
          CREATE INDEX [IX_HerdDataImports_Source_ReportDate] ON [dbo].[HerdDataImports]([Source],[ReportDate]);
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name]=N'IX_AnimalIdentityMappings_AnimalId' AND [object_id]=OBJECT_ID(N'dbo.AnimalIdentityMappings'))
          CREATE INDEX [IX_AnimalIdentityMappings_AnimalId] ON [dbo].[AnimalIdentityMappings]([AnimalId]);
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name]=N'IX_AnimalIdentityMappings_Source_SourceKey' AND [object_id]=OBJECT_ID(N'dbo.AnimalIdentityMappings'))
          CREATE UNIQUE INDEX [IX_AnimalIdentityMappings_Source_SourceKey] ON [dbo].[AnimalIdentityMappings]([Source],[SourceKey]);
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name]=N'IX_AnimalDataRecords_HerdDataImportId' AND [object_id]=OBJECT_ID(N'dbo.AnimalDataRecords'))
          CREATE INDEX [IX_AnimalDataRecords_HerdDataImportId] ON [dbo].[AnimalDataRecords]([HerdDataImportId]);
        IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE [name]=N'IX_AnimalDataRecords_AnimalId_Source_ReportDate' AND [object_id]=OBJECT_ID(N'dbo.AnimalDataRecords'))
          CREATE INDEX [IX_AnimalDataRecords_AnimalId_Source_ReportDate] ON [dbo].[AnimalDataRecords]([AnimalId],[Source],[ReportDate]);

        IF OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') IS NOT NULL
          AND NOT EXISTS (SELECT 1 FROM [dbo].[__EFMigrationsHistory] WHERE [MigrationId]=N'20260810200130_AddHerdDataAnalytics')
          INSERT INTO [dbo].[__EFMigrationsHistory]([MigrationId],[ProductVersion])
            VALUES (N'20260810200130_AddHerdDataAnalytics', N'10.0.9');
        """);
}
