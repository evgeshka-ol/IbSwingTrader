using IbSwingTrader.Common.Time;

var command = args.FirstOrDefault();
var journal = new RunJournal();
var startedAt = DateTimeOffset.UtcNow;
var tracksRun = command is "get-candidates" or "evaluate-candidates";
var wrappedJournalPath = tracksRun ? Environment.GetEnvironmentVariable("IBSWINGTRADER_RUN_JOURNAL") : null;

try
{
    if (!string.IsNullOrWhiteSpace(wrappedJournalPath))
    {
        journal.OpenWrapped(wrappedJournalPath);
        RecordStart();
    }

    var serviceProvider = new ServiceCollection()
        .AddIbSwingTrader(journal)
        .BuildServiceProvider();

    using var scope = serviceProvider.CreateScope();
    var services = scope.ServiceProvider;

    if (tracksRun && !journal.IsActive)
    {
        OpenManualJournal(services.GetRequiredService<IAgentPathService>().GetLogsFolder());
    }

    var logger = services.GetRequiredService<ITextLogger>();

    if (args.Length == 0)
    {
        logger.Info("Usage:");
        logger.Info("  build-dataset <trades.csv> <dataset.csv>");
        logger.Info("  build-research-dataset");
        logger.Info("  get-candidates");
        logger.Info("  evaluate-candidates");
        logger.Info("  refresh-evaluation-feedback");
        logger.Info("  sort-candidates");
        logger.Info("  sort-evaluation-dataset");
        logger.Info("  normalize-reports");
        logger.Info("  clean-up");
        logger.Info("  get-scanner-params");
        logger.Info("  download-fundamental-snapshot");
        return;
    }

    switch (command)
    {
        case "build-dataset":
            await services
                .GetRequiredService<BuildDatasetCommand>()
                .RunAsync();
            break;

        case "build-research-dataset":
            await services
                .GetRequiredService<BuildResearchDatasetCommand>()
                .RunAsync();
            break;

        case "get-candidates":
            await services
                .GetRequiredService<GetCandidatesCommand>()
                .RunAsync();
            break;

        case "evaluate-candidates":
            await services
                .GetRequiredService<EvaluateCandidatesCommand>()
                .RunAsync();
            break;

        case "refresh-evaluation-feedback":
            await services
                .GetRequiredService<IEvaluationDatasetBuilder>()
                .RefreshFeedbackAsync();
            break;

        case "sort-evaluation-dataset":
            await services.GetRequiredService<IEvaluationDatasetBuilder>().SortReportAsync();
            break;

        case "sort-candidates":
            await services.GetRequiredService<ICandidateFileService>()
                .NormalizeAsync(services.GetRequiredService<IAgentPathService>().GetCandidatesFile());
            break;

        case "normalize-reports":
            await services
                .GetRequiredService<NormalizeReportsCommand>()
                .RunAsync();
            break;

        case "clean-up":
            await services
                .GetRequiredService<CleanUpCommand>()
                .RunAsync();
            break;

        case "get-scanner-params":
            await services
                .GetRequiredService<GetScannerParamsCommand>()
                .RunAsync();
            break;

        case "download-fundamental-snapshot":
            await services
                .GetRequiredService<DownloadFundamentalSnapshotCommand>()
                .RunAsync();
            break;

        default:
            logger.Error("Unknown command");
            break;
    }
}
catch (TwsConnectionException ex)
{
    var message =
        $"ERROR | Не удалось подключиться к TWS/IB Gateway по адресу {ex.Host}:{ex.Port}. " +
        "Запустите TWS или IB Gateway и проверьте, что API-подключения разрешены и порт указан верно.";

    RecordFailure(message);
}
catch (Exception ex)
{
    RecordFailure($"FATAL STARTUP ERROR{Environment.NewLine}{ex}");
}
finally
{
    if (journal.IsActive && !journal.WrapperOwnsCompletion)
    {
        try
        {
            var status = Environment.ExitCode == 0 ? "Succeeded" : "Failed";
            journal.Write("CLI", $"Event=Completed; Status={status}; ExitCode={Environment.ExitCode}");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Could not record run completion: {ex.Message}");
            Environment.ExitCode = 1;
        }
    }
}

void RecordStart() =>
    journal.Write("CLI", $"Event=Started; StartedAt={MarketTime.ToExchange(startedAt):O}; ProcessId={Environment.ProcessId}");

void OpenManualJournal(string directory)
{
    journal.OpenManual(directory, command!);
    RecordStart();
}

void RecordFailure(string message)
{
    Environment.ExitCode = 1;
    Console.Error.WriteLine(message);

    try
    {
        if (tracksRun)
        {
            if (!journal.IsActive && string.IsNullOrWhiteSpace(wrappedJournalPath))
                OpenManualJournal(Path.Combine(AppContext.BaseDirectory, "logs"));

            journal.Write("ERROR", message);
        }
        else
        {
            var fallbackPath = Path.Combine(AppContext.BaseDirectory, "startup-fatal.log");
            File.AppendAllText(fallbackPath, $"{MarketTime.ToExchange(DateTimeOffset.UtcNow):O} {message}{Environment.NewLine}");
        }
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Could not record run failure: {ex.Message}");
    }
}
