using Microsoft.Extensions.Configuration;
using SPIC.Core.Entities;
using SPIC.Core.Help;
using SPIC.MauiBlazorApp.Shared.Services;

namespace SPIC.RegressionHarness;

/// <summary>
/// Which guide sections a signed-in user sees: a section shows when the user can open one of its
/// routes (RouteAccess), narrowed by action rights ("Page.Action"), role and designation name.
/// A wrong answer here shows people guides for screens they cannot use - the spec's anti-goal.
/// </summary>
internal static class HelpCatalogTests
{
	private const string Publicity = """
		---
		module: publicity
		title: Publicity
		order: 40
		---

		::: section raise-request
		title: Raise a publicity request
		routes: /PublicityRequest/new
		for: PublicityRequest.Entry

		Tap New request.
		:::

		::: section review
		title: Review requests
		routes: /PublicityReview

		Open a request and review it.
		:::

		::: section dispatch
		title: Dispatch material
		routes: /PublicityReview/{id}/dispatch
		designations: ADMIN-MD CS, DGM-MD CS

		Courier docket number goes here.
		:::

		::: section review-one
		title: Review one request
		routes: /PublicityReview/{id}

		Open one request.
		:::

		::: section consolidation
		title: Approve many requests together
		routes: /PublicityReview/consolidation

		Tick several requests.
		:::
		""";

	public static void Run()
	{
		Console.WriteLine("Help catalog");

		RmdoSeesRaiseNotReview();
		ViewOnlyRmdoDoesNotSeeRaise();
		ReviewerWithoutMdCsDoesNotSeeDispatch();
		MdCsAdminSeesDispatch();
		QuestionButtonFindsSectionForEditUrl();
		QuestionButtonFallsBackToModuleThenNull();
		SearchOnlyReturnsVisibleSections();
		NonEnglishIsMachineTranslatedUntilApproved();
		LiteralRouteBeatsParameterRoute();
		AppSchemeUrlFromIosFindsSection();
		ApprovalOfOtherTextDoesNotHideNote();
		SignedOutUserSeesNothing();
		AdminSeesEverything();
		DeskFollowsMenuNotOpenRoute();
		JmdoSeesSampleStepsReachedFromTasks();
	}

	// The Sample Collection menu is hidden from JMDO, but the Soil Sample task opens the pages behind it.
	private static void JmdoSeesSampleStepsReachedFromTasks()
	{
		const string samples = """
			---
			module: samples
			title: Samples
			order: 1
			---

			::: section list
			title: My collections
			routes: /SampleCollection

			Find a collection.
			:::

			::: section collect
			title: Collect a sample
			routes: /SampleCollection/new

			Record the sample.
			:::
			""";
		var lib = HelpLibraryTests.Library(("help/samples/guide.en.md", samples));
		Check.Equal("JMDO with Tasks Allocation sees collect, not the list", "collect",
			Ids(Catalog(TestLogin.As(AppRole.JMDO, "TasksAllocation.View,SampleCollection.View"), lib)));
		Check.Equal("JMDO without Tasks Allocation sees neither", "",
			Ids(Catalog(TestLogin.As(AppRole.JMDO, "SampleCollection.View"), lib)));
		Check.Equal("MDO still sees both", "list,collect",
			Ids(Catalog(TestLogin.As(AppRole.MDO, "SampleCollection.View"), lib)));
	}

	private static void AdminSeesEverything() =>
		Check.Equal("Admin sees every section", "raise-request,review,dispatch,review-one,consolidation",
			Ids(Catalog(TestLogin.As(AppRole.Admin, ""))));

	// /Community opens for every signed-in user, but its menu entry follows the designation.
	private static void DeskFollowsMenuNotOpenRoute()
	{
		const string community = """
			---
			module: community
			title: Community
			order: 1
			---

			::: section list
			title: Discussions
			routes: /Community

			Read and ask.
			:::
			""";
		var lib = HelpLibraryTests.Library(("help/community/guide.en.md", community));
		Check.Equal("no Community menu: no Community desk", 0,
			Catalog(TestLogin.As(AppRole.RM, "Dashboard.View"), lib).VisibleModules("en").Count);
		Check.Equal("Community menu: desk shown", 1,
			Catalog(TestLogin.As(AppRole.RM, "Community.View"), lib).VisibleModules("en").Count);
	}

	// Final review (Important 1): /PublicityReview/consolidation must not open the {id} section listed before it.
	private static void LiteralRouteBeatsParameterRoute()
	{
		var catalog = Catalog(TestLogin.As(AppRole.RM, "PublicityReview.View", "RM"));
		Check.Equal("? on a literal route prefers it over a {id} sibling", "consolidation",
			catalog.ForPath("/PublicityReview/consolidation", "en")?.Section.Id);
		Check.Equal("? on a numeric id still opens the {id} section", "review-one",
			catalog.ForPath("/PublicityReview/42", "en")?.Section.Id);
	}

	// Final review (Important 2): BlazorWebView on iOS / MacCatalyst uses app://0.0.0.1/...
	private static void AppSchemeUrlFromIosFindsSection()
	{
		var catalog = Catalog(TestLogin.As(AppRole.RMD, "PublicityRequest.View,PublicityRequest.Entry"));
		Check.Equal("? works on an app:// URL", "raise-request",
			catalog.ForPath("app://0.0.0.1/PublicityRequest/new", "en")?.Section.Id);
	}

	// Final review (Important 4): an approval of different translated text must not hide the note.
	private static void ApprovalOfOtherTextDoesNotHideNote()
	{
		var en = HelpGuideParser.Parse("publicity", "en", Publicity);
		var review = en.Sections.Single(s => s.Id == "review");
		var tamil = $"""
			::: section review
			title: மதிப்பாய்வு
			source-hash: {HelpHash.Of(review.Title, review.Body)}

			கோரிக்கையைத் திறக்கவும்.
			:::
			""";
		var catalog = Catalog(TestLogin.As(AppRole.RM, "PublicityReview.View", "RM"), Library(("help/publicity/guide.ta.md", tamil)));
		catalog.ApprovedKeys = _ => new HashSet<string> { HelpCatalog.ApprovalKey("publicity", "review", "0000000000000000") };
		var section = catalog.VisibleModules("ta").Single().Sections.Single(s => s.Section.Id == "review");
		Check.That("approval of older translated text keeps the note", section.MachineTranslated);
	}

	// Final review (minor 15): a signed-out state must not list route-only sections.
	private static void SignedOutUserSeesNothing() =>
		Check.Equal("signed-out user sees no guides", 0, Catalog(TestLogin.SignedOut()).VisibleModules("en").Count);

	private static HelpLibrary Library(params (string, string)[] extra)
	{
		var files = new List<(string, string)> { ("help/publicity/guide.en.md", Publicity) };
		files.AddRange(extra);
		return HelpLibraryTests.Library(files.ToArray());
	}

	private static HelpCatalog Catalog(LoginState login, HelpLibrary? lib = null) =>
		new(lib ?? Library(), login, new ConfigurationBuilder().Build());

	private static string Ids(HelpCatalog catalog) =>
		string.Join(",", catalog.VisibleModules("en").SelectMany(m => m.Sections).Select(s => s.Section.Id));

	// Changed 2026-12-16 (RMD Publicity Review view-only access): RMD can now always open
	// /PublicityReview and /PublicityReview/{id} (LoginState.CanViewPublicityReview), regardless of
	// Designation/RoleAccess - IsVisible asks RouteAccess the same question PageGuard does, so
	// "review" (bare list) and "review-one" ({id} detail) now correctly show alongside
	// "raise-request". "dispatch" and "consolidation" stay hidden: their routes
	// (/PublicityReview/{id}/dispatch, /PublicityReview/consolidation) are NOT part of the RMD
	// bypass and "dispatch" also keeps its own ADMIN-MD CS/DGM-MD CS designation restriction.
	private static void RmdoSeesRaiseNotReview() =>
		Check.Equal("RMDO with Entry sees raise-request plus view-only review", "raise-request,review,review-one",
			Ids(Catalog(TestLogin.As(AppRole.RMD, "PublicityRequest.View,PublicityRequest.Entry"))));

	// "raise-request" needs the PublicityRequest.Entry action token (still correctly hidden without
	// it) - but "review"/"review-one" are gated on ROLE+route reachability only, never a RoleAccess
	// action token, so they still show even for a view-only (no Entry) RMD.
	private static void ViewOnlyRmdoDoesNotSeeRaise()
	{
		var catalog = Catalog(TestLogin.As(AppRole.RMD, "PublicityRequest.View"));
		Check.Equal("view-only RMDO still sees Review (not Raise)", "review,review-one", Ids(catalog));
	}

	private static void ReviewerWithoutMdCsDoesNotSeeDispatch() =>
		Check.Equal("RM reviewer sees review sections, not dispatch", "review,review-one,consolidation",
			Ids(Catalog(TestLogin.As(AppRole.RM, "PublicityReview.View", "RM"))));

	private static void MdCsAdminSeesDispatch() =>
		Check.Equal("ADMIN-MD CS sees review and dispatch", "review,dispatch,review-one,consolidation",
			Ids(Catalog(TestLogin.As(AppRole.MDAdmin, "PublicityReview.View", "ADMIN-MD CS"))));

	private static void QuestionButtonFindsSectionForEditUrl()
	{
		var catalog = Catalog(TestLogin.As(AppRole.MDAdmin, "PublicityReview.View", "admin-md cs"));
		Check.Equal("? on a dispatch URL opens dispatch", "dispatch",
			catalog.ForPath("https://app/PublicityReview/77/dispatch?x=1", "en")?.Section.Id);
	}

	private static void QuestionButtonFallsBackToModuleThenNull()
	{
		var catalog = Catalog(TestLogin.As(AppRole.MDAdmin, "PublicityReview.View", "ADMIN-MD CS"));
		Check.Equal("? on an unguided page of a guided module opens that module", "review",
			catalog.ForPath("/PublicityReview/77/history/all", "en")?.Section.Id);
		Check.That("? on an unrelated page finds nothing", catalog.ForPath("/StockReport", "en") is null);
	}

	private static void SearchOnlyReturnsVisibleSections()
	{
		var rm = Catalog(TestLogin.As(AppRole.RM, "PublicityReview.View", "RM"));
		Check.Equal("RM search for a dispatch-only word finds nothing", 0, rm.Search("docket", "en").Count);
		var md = Catalog(TestLogin.As(AppRole.MDAdmin, "PublicityReview.View", "ADMIN-MD CS"));
		Check.Equal("MD CS search finds the dispatch section", "dispatch", md.Search("DOCKET", "en").Single().Section.Section.Id);
	}

	private static void NonEnglishIsMachineTranslatedUntilApproved()
	{
		var en = HelpGuideParser.Parse("publicity", "en", Publicity);
		var review = en.Sections.Single(s => s.Id == "review");
		var tamil = $"""
			::: section review
			title: மதிப்பாய்வு
			source-hash: {HelpHash.Of(review.Title, review.Body)}
			confidence: ok

			கோரிக்கையைத் திறக்கவும்.
			:::
			""";
		var catalog = Catalog(TestLogin.As(AppRole.RM, "PublicityReview.View", "RM"),
			Library(("help/publicity/guide.ta.md", tamil)));

		var section = catalog.VisibleModules("ta").Single().Sections.Single(s => s.Section.Id == "review");
		Check.That("Tamil section is machine translated by default", section.MachineTranslated && !section.IsFallbackEnglish);

		var shownTamil = HelpGuideParser.Parse("publicity", "ta", tamil).Sections.Single();
		catalog.ApprovedKeys = _ => new HashSet<string> { HelpCatalog.ApprovalKey("publicity", "review", HelpHash.Of(shownTamil.Title, shownTamil.Body)) };
		var approved = catalog.VisibleModules("ta").Single().Sections.Single(s => s.Section.Id == "review");
		Check.That("approved Tamil section is not labelled", !approved.MachineTranslated);

		var english = catalog.VisibleModules("en").Single().Sections.Single(s => s.Section.Id == "review");
		Check.That("English is never labelled", !english.MachineTranslated && !english.IsFallbackEnglish);
	}
}
