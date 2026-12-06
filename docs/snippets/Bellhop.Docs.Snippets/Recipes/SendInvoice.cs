using Bellhop.Attributes;
using Bellhop.Jobs;
using Mediator;

namespace Bellhop.Docs.Snippets.Recipes;

#region mediator-request
[JobName("send-invoice")]
public sealed record SendInvoice(Guid InvoiceId) : IJob, IRequest;

public sealed class SendInvoiceHandler(IInvoiceMailer mailer) : IRequestHandler<SendInvoice>
{
    public async ValueTask<Unit> Handle(SendInvoice request, CancellationToken cancellationToken)
    {
        await mailer.SendAsync(request.InvoiceId, cancellationToken);
        return Unit.Value;
    }
}
#endregion
