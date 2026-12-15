using Microsoft.Extensions.DependencyInjection;

namespace IbSwingTrader.App.Bootstrap
{
    public static class DependencyInjection
    {
        public static IServiceCollection AddIbSwingTrader(
            this IServiceCollection services, RunJournal? journal = null)
        {
            // core settings
            services.AddSingleton<IAgentSettingsProvider>(
                _ => new AgentSettingsProvider(Path.Combine(AppContext.BaseDirectory, "agentsettings.json")));

            services.AddSingleton<IAgentPathService, AgentPathService>();

            // section settings providers
            services.AddSingleton<ITwsSettingsProvider, TwsSettingsProvider>();
            services.AddSingleton<IMarketSettingsProvider, MarketSettingsProvider>();
            services.AddSingleton<IBuildDatasetSettingsProvider, BuildDatasetSettingsProvider>();
            services.AddSingleton<IBuildEvaluationDatasetSettingsProvider, BuildEvaluationDatasetSettingsProvider>();
            services.AddSingleton<IResearchSettingsProvider, ResearchSettingsProvider>();
            services.AddSingleton<IFeatureCalculationSettingsProvider, FeatureCalculationSettingsProvider>();
            services.AddSingleton<IGetCandidatesSettingsProvider, GetCandidatesSettingsProvider>();
            services.AddSingleton<ICandidateEvaluationSettingsProvider, CandidateEvaluationSettingsProvider>();
            services.AddSingleton<ICleanUpSettingsProvider, CleanUpSettingsProvider>();
            services.AddSingleton<INormalizeReportsSettingsProvider, NormalizeReportsSettingsProvider>();
            services.AddSingleton<ICsvTradeReaderSettingsProvider, CsvTradeReaderSettingsProvider>();
            services.AddSingleton<IMarketSessionSettingsProvider, MarketSessionSettingsProvider>();
            services.AddSingleton<ILoggingSettingsProvider, LoggingSettingsProvider>();

            // shared infrastructure
            services.AddSingleton<IObjectPropertyReader, ObjectPropertyReader>();
            services.AddSingleton<ICompositePropertyJsonBuilder, CompositePropertyJsonBuilder>();
            services.AddSingleton<INumberTextFormatter, NumberTextFormatter>();
            services.AddSingleton<IArrayCellFormatter, ArrayCellFormatter>();
            services.AddSingleton<IConsoleColorWriter>(_ => new ConsoleColorWriter(journal));
            // TextLogger journals its own messages. Its console writer only renders them.
            services.AddSingleton<ITextLogger>(provider => new TextLogger(
                provider.GetRequiredService<IAgentPathService>(),
                new ConsoleColorWriter(),
                provider.GetRequiredService<ILoggingSettingsProvider>(),
                journal));
            services.AddSingleton<ICandidateCsvRowBuilder, CandidateCsvRowBuilder>();
            services.AddSingleton<ICandidateFileService, CandidateFileService>();
            services.AddSingleton<ICandidateResultWriter, CandidateResultWriter>();
            services.AddSingleton<IWishListResultWriter, WishListResultWriter>();
            services.AddSingleton<ReversalWatchList>();

            // tws / market data
            services.AddSingleton<ITwsConnection, TwsConnection>();
            services.AddSingleton<IMarketDataProvider, TwsMarketDataProvider>();
            services.AddSingleton<IContractResolver, TwsContractResolver>();
            services.AddSingleton<IStockUniverseProvider, TwsStockUniverseProvider>();

            // market sessions
            services.AddSingleton<ILocalMarketScheduleProvider, LocalMarketScheduleProvider>();
            services.AddSingleton<IMarketScheduleCache, InMemoryMarketScheduleCache>();
            services.AddSingleton<ITwsMarketScheduleProvider, TwsMarketScheduleProvider>();
            services.AddSingleton<IMarketScheduleResolver, MarketScheduleResolver>();
            services.AddSingleton<IMarketGapAnalyzer, MarketGapAnalyzer>();
            services.AddSingleton<IMarketCoverageService, MarketCoverageService>();

            // historical
            services.AddSingleton<IFailedHistoryRequestTableFormatter, FailedHistoryRequestTableFormatter>();
            services.AddSingleton<IHistoricalRequestThrottler, HistoricalRequestThrottler>();
            services.AddSingleton<IHistoricalCache, HistoricalCache>();
            services.AddSingleton<IHistoricalRetryPolicy, HistoricalRetryPolicy>();
            services.AddSingleton<IHistoricalDataService, HistoricalDataService>();
            services.AddSingleton<IAmbiguousBarResolver, AmbiguousBarResolver>();

            // dataset / analysis
            services.AddSingleton<ICsvTradeReader, CsvTradeReader>();
            services.AddSingleton<ITradePositionMerger, TradePositionMerger>();
            services.AddSingleton<IFeatureEngine, FeatureEngine>();
            services.AddSingleton<ICsvWriter, CsvDatasetWriter>();
            services.AddSingleton<IEvaluationDatasetCsvService, EvaluationDatasetCsvService>();
            services.AddSingleton<IEvaluationDatasetBuilder, EvaluationDatasetBuilder>();
            services.AddSingleton<ITradeDatasetBuilder, TradeDatasetBuilder>();

            // wish list
            services.AddSingleton<IWishListFilter, WishListFilter>();
            services.AddSingleton<IWishListScore, WishListScore>();
            services.AddSingleton<IWishListReader, WishListReader>();
            services.AddSingleton<IWishListMerger, WishListMerger>();

            // candidate search
            services.AddSingleton<ICandidateSignalAnalyzer, CandidateSignalAnalyzer>();
            services.AddSingleton<IBollingerFigureAnalyzer, BollingerFigureAnalyzer>();
            services.AddSingleton<ICandidateScore, CandidateScore>();
            services.AddSingleton<IStockPreFilter, StockPreFilter>();
            services.AddSingleton<ICandidateFilter, CandidateFilter>();
            services.AddSingleton<ITradeBuilder, TradeBuilder>();
            services.AddSingleton<IScanCodeInfoService, ScanCodeInfoService>();
            services.AddSingleton<ICandidateFinder, CandidateFinder>();

            // candidate evaluation
            services.AddSingleton<ICandidateEvaluator, CandidateEvaluator>();
            services.AddSingleton<ICandidatePatternVerdictService, CandidatePatternVerdictService>();
            services.AddSingleton<IJsonFileService, JsonFileService>();
            services.AddSingleton<ICandidateEvaluationCsvService, CandidateEvaluationCsvService>();
            services.AddSingleton<IProcessedCandidateFilesService, ProcessedCandidateFilesService>();
            services.AddSingleton<IFileHashService, FileHashService>();

            // commands
            services.AddTransient<BuildDatasetCommand>();
            services.AddTransient<BuildResearchDatasetCommand>();
            services.AddTransient<GetCandidatesCommand>();
            services.AddTransient<EvaluateCandidatesCommand>();
            services.AddTransient<NormalizeEvaluationsCommand>();
            services.AddTransient<NormalizeReportsCommand>();
            services.AddTransient<CleanUpCommand>();
            services.AddTransient<GetScannerParamsCommand>();
            services.AddTransient<DownloadFundamentalSnapshotCommand>();

            return services;
        }
    }
}
