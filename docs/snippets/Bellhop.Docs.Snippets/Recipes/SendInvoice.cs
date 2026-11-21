using Bellhop.Attributes;
using Bellhop.Jobs;
using MediatR;

namespace Bellhop.Docs.Snippets.Recipes;

#region mediatr-request
[JobName("send-invoice")]
public sealed record SendInvoice(Guid InvoiceId) : IJob, IRequest;

public sealed class SendInvoiceHandler(IInvoiceMailer mailer) : IRequestHandler<SendInvoice>
{
    public Task Handle(SendInvoice request, CancellationToken cancellationToken) =>
        mailer.SendAsync(request.InvoiceId, cancellationToken);
}
#endregion
