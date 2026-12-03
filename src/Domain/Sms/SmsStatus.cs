namespace AxilRep.Domain.Sms;

/// <summary>Lifecycle of one SMS row in the sms_messages table.</summary>
public enum SmsStatus
{
    Queued,
    Sent,
    Delivered,
    Failed
}
