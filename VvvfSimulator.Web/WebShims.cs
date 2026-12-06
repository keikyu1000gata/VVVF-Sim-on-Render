using VvvfSimulator.GUI.TaskViewer;

namespace VvvfSimulator.GUI.TaskViewer
{
    public class TaskProgress
    {
        public double Total { get; set; } = 0;
        public double Progress { get; set; } = 0;
        public bool Cancel { get; set; } = false;
    }
}

namespace VvvfSimulator.Generation
{
    public class GenerateCommon
    {
        public class GenerationParameter(
            Data.BaseFrequency.StructCompiled BaseFrequencyData,
            Data.Vvvf.Struct VvvfData,
            Data.TrainAudio.Struct TrainData,
            TaskProgress? Progress = null)
        {
            public Data.BaseFrequency.StructCompiled BaseFrequencyData { get; set; } = BaseFrequencyData;
            public Data.Vvvf.Struct VvvfData { get; set; } = VvvfData;
            public Data.TrainAudio.Struct TrainData { get; set; } = TrainData;
            public TaskProgress Progress { get; set; } = Progress ?? new TaskProgress();
        }
    }
}
