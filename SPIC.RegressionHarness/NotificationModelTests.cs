using Microsoft.EntityFrameworkCore;
using SPIC.Core.Entities;
using SPIC.Notifications;
using SPIC.Notifications.Abstractions;
using Spic.Infrastructure.Data;

namespace SPIC.RegressionHarness;

/// <summary>Notification service foundation: enums, options defaults and the EF model (table names, indexes, relations).</summary>
internal static class NotificationModelTests
{
	public static void Run()
	{
		Console.WriteLine("Notification model");

		Check.Equal("NotSent is the after-retries status", 6, (int)NotificationStatus.NotSent);
		Check.Equal("MaxRetries defaults to 5", 5, new NotificationOptions().MaxRetries);
		Check.That("default delays are 1,5,30,120,360", new NotificationOptions().RetryDelaysMinutes.SequenceEqual(new[] { 1, 5, 30, 120, 360 }));

		// Npgsql options only (nothing connects): the InMemory provider drops the relational model (table names,
		// column types, index filters), which these checks need.
		using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
			.UseNpgsql("Host=localhost;Database=model_only;Username=x;Password=x")
			.Options);

		var et = db.Model.FindEntityType(typeof(NotificationMessage))!;
		Check.Equal("table name", "NotificationMessages", et.GetTableName());
		Check.That("unique (SourceModule, SourceKey, Channel, Recipient)", et.GetIndexes().Any(i => i.IsUnique &&
			i.Properties.Select(p => p.Name).SequenceEqual(new[] { "SourceModule", "SourceKey", "Channel", "Recipient" })));
		Check.That("idempotency index only applies when SourceKey is set",
			et.GetIndexes().Single(i => i.IsUnique).GetFilter() == "\"SourceKey\" IS NOT NULL");
		Check.That("dispatcher index (Status, NextAttemptAt)", et.GetIndexes().Any(i =>
			i.Properties.Select(p => p.Name).SequenceEqual(new[] { "Status", "NextAttemptAt" })));
		Check.That("receipt index (ProviderMessageId)", et.GetIndexes().Any(i =>
			i.Properties.Select(p => p.Name).SequenceEqual(new[] { "ProviderMessageId" })));
		Check.That("PayloadJson is jsonb", et.FindProperty("PayloadJson")!.GetColumnType() == "jsonb");
		Check.Equal("Recipient length", 200, et.FindProperty("Recipient")!.GetMaxLength());
		Check.Equal("TargetUserId length", 450, et.FindProperty("TargetUserId")!.GetMaxLength());
		Check.Equal("ErrorMessage length", 1000, et.FindProperty("ErrorMessage")!.GetMaxLength());

		var attachFk = et.GetNavigations().Single(n => n.Name == nameof(NotificationMessage.Attachments)).ForeignKey;
		Check.That("attachments cascade on message delete", attachFk.DeleteBehavior == DeleteBehavior.Cascade);
		Check.That("device FK is SetNull", et.GetForeignKeys().Single(f => f.PrincipalEntityType.ClrType == typeof(NotificationDevice)).DeleteBehavior == DeleteBehavior.SetNull);
		Check.That("client FK is SetNull", et.GetForeignKeys().Single(f => f.PrincipalEntityType.ClrType == typeof(NotificationApiClient)).DeleteBehavior == DeleteBehavior.SetNull);

		Check.That("device TokenHash unique", db.Model.FindEntityType(typeof(NotificationDevice))!.GetIndexes().Any(i => i.IsUnique && i.Properties.Single().Name == "TokenHash"));
		Check.That("api client KeyHash unique", db.Model.FindEntityType(typeof(NotificationApiClient))!.GetIndexes().Any(i => i.IsUnique && i.Properties.Single().Name == "KeyHash"));
		Check.Equal("attachments table name", "NotificationAttachments", db.Model.FindEntityType(typeof(NotificationAttachment))!.GetTableName());

		// Delivery carries the real recipient separately from the stored (possibly masked) one.
		var message = new NotificationMessage { Recipient = "98xxxxx210" };
		var delivery = new NotificationDelivery(message, "919876543210", new NotificationPayload(), Array.Empty<NotificationAttachment>(), null);
		Check.Equal("delivery recipient is independent of the stored recipient", "919876543210", delivery.Recipient);
	}
}
