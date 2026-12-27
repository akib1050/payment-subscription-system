namespace PaymentHub.Domain;

public enum UserRole { Customer, Admin }

public enum BillingInterval { Month, Year }

public enum SubscriptionStatus { Incomplete, IncompleteExpired, Trialing, Active, PastDue, Canceled, Unpaid, Paused }

public enum InvoiceStatus { Draft, Open, Paid, Uncollectible, Void }

public enum PaymentStatus { Processing, RequiresAction, Succeeded, Failed, Canceled, PartiallyRefunded, Refunded }

public enum RefundStatus { Pending, Succeeded, Failed, Canceled }

public enum WebhookEventStatus { Pending, Processing, Processed, Ignored, Failed, DeadLetter }
