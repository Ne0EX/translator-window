using Microsoft.ML.Data;

namespace Tsuzuki.Processing.TextProcessing
{
    public class OutputTextPrediction
    {
        [ColumnName("Score")]
        public float Validity;
    }
}
