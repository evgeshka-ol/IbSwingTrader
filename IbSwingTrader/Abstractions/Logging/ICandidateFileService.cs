namespace IbSwingTrader.Abstractions.Logging
{
    public interface ICandidateFileService
    {
        Task<CandidateFileDocument> ReadAsync(string candidatesPath);

        Task<CandidateFileDocument> ReadHistoryAsync(string candidatesPath) => ReadAsync(candidatesPath);

        Task WriteAsync(
            string candidatesPath,
            CandidateFileDocument document,
            IEnumerable<CandidateDetails> currentScanOutput);

        Task NormalizeAsync(string candidatesPath);
    }
}
