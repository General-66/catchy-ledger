using Serilog;
using Serilog.Events;
using Serilog.Formatting.Compact;

namespace Ledger.Api.Logging;

/// <summary>
/// Structured logging with Serilog. Every log event is a message plus named properties, such as CorrelationId and
/// StatusCode, that a tool like Seq can search and filter on, instead of one long line of text.
/// </summary>
public static class LedgerLogging
{
    /// <summary>
    /// Sends every log event to the console, and in Development also to a daily file and to Seq. Settings, all optional:
    /// Logs:MinimumLevel (Information by default), Logs:FilePath and Logs:SeqUrl.
    /// </summary>
    public static WebApplicationBuilder AddLedgerLogging(this WebApplicationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        // preserveStaticLogger: each running copy of the API gets a logger of its own, and Serilog's static Log.Logger is
        // left alone. The tests run several copies in one process; with a shared static logger, stopping one would
        // silence the rest.
        builder.Services.AddSerilog((services, logger) =>
        {
            var configuration = services.GetRequiredService<IConfiguration>();
            var environment = services.GetRequiredService<IHostEnvironment>();

            logger
                .MinimumLevel.Is(configuration.GetValue("Logs:MinimumLevel", LogEventLevel.Information))
                // ASP.NET Core writes several Information lines per request. UseLedgerRequestLogging writes one instead.
                .MinimumLevel.Override("Microsoft.AspNetCore", LogEventLevel.Warning)
                .Enrich.FromLogContext()
                .Enrich.WithProperty("Application", "Ledger.Api")
                .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {CorrelationId} {Message:lj}{NewLine}{Exception}");

            // One file per day, such as logs/ledger-20261130.clef, each line a JSON object (compact log event format).
            var filePath = configuration["Logs:FilePath"];
            if (!string.IsNullOrWhiteSpace(filePath))
            {
                logger.WriteTo.File(
                    new CompactJsonFormatter(),
                    Path.Combine(environment.ContentRootPath, filePath),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 14);
            }

            // Seq collects events in batches in the background. If it isn't running, the API carries on regardless.
            var seqUrl = configuration["Logs:SeqUrl"];
            if (!string.IsNullOrWhiteSpace(seqUrl))
            {
                logger.WriteTo.Seq(seqUrl);
            }
        }, preserveStaticLogger: true);

        return builder;
    }

    /// <summary>One log event per request, when it finishes: method, path, status, time taken and who asked.</summary>
    public static WebApplication UseLedgerRequestLogging(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.UseSerilogRequestLogging(options =>
        {
            // The API's own logger, from AddLedgerLogging. Left unset, this middleware would write to Serilog's static
            // Log.Logger, which preserveStaticLogger leaves silent, and no request would ever be logged.
            options.Logger = app.Services.GetRequiredService<Serilog.ILogger>();
            options.MessageTemplate = "{RequestMethod} {RequestPath} answered {StatusCode} in {Elapsed:0} ms";
            options.EnrichDiagnosticContext = (diagnostics, http) => diagnostics.Set("Actor", http.User.Identity?.Name);
        });

        return app;
    }
}
