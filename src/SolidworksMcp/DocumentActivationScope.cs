using SolidWorks.Interop.sldworks;
using SolidWorks.Interop.swconst;

namespace SolidworksMcp;

public sealed partial class SwWorker
{
    /// <summary>
    /// Ensures targetDoc is active once at the entry of a multi-stage or ray-casting analysis call
    /// and restores the previously active document on Dispose without masking primary exceptions.
    /// </summary>
    internal sealed class DocumentActivationScope : IDisposable
    {
        readonly SwWorker worker;
        readonly string? prevActiveTitle;
        readonly bool switched;
        bool disposed;

        public DocumentActivationScope(SwWorker worker, IModelDoc2 targetDoc, string documentHandle)
        {
            this.worker = worker;
            if (!Same(targetDoc, worker.App.ActiveDoc))
            {
                prevActiveTitle = (worker.App.ActiveDoc as IModelDoc2)?.GetTitle();
                worker.Activate(documentHandle);
                switched = true;
            }
        }

        public bool Switched => switched;

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            if (switched && !string.IsNullOrEmpty(prevActiveTitle))
            {
                int actErr = 0;
                try { worker.VerifyCurrentSession(); worker.App.ActivateDoc3(prevActiveTitle, false, (int)swRebuildOnActivation_e.swDontRebuildActiveDoc, ref actErr); }
                catch { }
            }
        }
    }

    DocumentActivationScope ActivateScope(IModelDoc2 targetDoc, string documentId) =>
        new(this, targetDoc, documentId);
}
