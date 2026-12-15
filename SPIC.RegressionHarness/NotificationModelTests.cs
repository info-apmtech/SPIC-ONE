using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
		Check.That("default delays are 1,5,30,120,360", new NotificationOptions().EffectiveRetryDelaysMinutes.SequenceEqual(new[] { 1, 5, 30, 120, 360 }));

		// Npgsql options only (nothing connects): the InMemory provider drops the relational model (table names,
		// column types, index filters), which these checks need.
		Binding();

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

	private static NotificationOptions Bind(Dictionary<string, string?> values)
	{
		var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
		var services = new ServiceCollection();
		services.AddSpicNotifications(config);
		using var provider = services.BuildServiceProvider();
		return provider.GetRequiredService<IOptions<NotificationOptions>>().Value;
	}

	private static void Binding()
	{
		var configured = Bind(new()
		{
			["Notifications:RetryDelaysMinutes:0"] = "2",
			["Notifications:RetryDelaysMinutes:1"] = "7",
			["Notifications:MaxRetries"] = "3",
		});
		Check.That("configured retry delays replace the defaults (exactly 2,7)", configured.EffectiveRetryDelaysMinutes.SequenceEqual(new[] { 2, 7 }),
			"got " + string.Join(",", configured.EffectiveRetryDelaysMinutes));
		Check.Equal("MaxRetries binds from Notifications:MaxRetries", 3, configured.MaxRetries);

		var unconfigured = Bind(new());
		Check.That("no config keeps the default delays (exactly 1,5,30,120,360)", unconfigured.EffectiveRetryDelaysMinutes.SequenceEqual(new[] { 1, 5, 30, 120, 360 }),
			"got " + string.Join(",", unconfigured.EffectiveRetryDelaysMinutes));
	}
}
