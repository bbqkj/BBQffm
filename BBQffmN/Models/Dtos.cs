using System.Collections.Generic;

namespace Ffm.Models
{
    /// <summary>单个视频处理任务的参数（对应旧工程 ProcessFileDto）</summary>
    public class ProcessFileDto
    {
        /// <summary>处理文件（已加引号）</summary>
        public string processFile { get; set; }

        /// <summary>目标文件（已加引号）</summary>
        public string targetFile { get; set; }

        /// <summary>旋转 / 翻转滤镜</summary>
        public string vf { get; set; }

        /// <summary>固定码率系数</summary>
        public string crf { get; set; }

        /// <summary>开始时间</summary>
        public string beginTime { get; set; }

        /// <summary>结束时间</summary>
        public string endTime { get; set; }

        /// <summary>合并列表文件</summary>
        public string concatFile { get; set; }
    }

    /// <summary>延迟执行队列中的一条命令（对应旧工程 ExecuteProcessDto）</summary>
    public class ExecuteProcessDto
    {
        /// <summary>命令参数列表</summary>
        public LinkedList<string> strArgList { get; set; }

        /// <summary>需要删除的文件列表</summary>
        public LinkedList<string> deleteFileList { get; set; }

        /// <summary>任务完成后要处理的源文件路径</summary>
        public string path { get; set; }

        /// <summary>输出回调类型：OutputConvertVideo / OutputGetPicBase</summary>
        public string outputConvertVideo { get; set; }

        /// <summary>片段时长（进度换算用）</summary>
        public System.TimeSpan timeDifference { get; set; }

        /// <summary>任务类型描述（日志用）</summary>
        public string state { get; set; }
    }
}
