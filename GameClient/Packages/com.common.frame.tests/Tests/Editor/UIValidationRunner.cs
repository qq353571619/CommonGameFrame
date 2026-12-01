#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Frame.Tests
{
    public static class UIValidationRunner
    {
        private static readonly HashSet<string> InfrastructureUiTests = new()
        {
            "ClosingPanelWithThrowingOnCloseReleasesLeaseAndRestoresPreviousPanel",
            "PushingPanelWithThrowingOnOpenRollsBackAndRestoresPreviousPanel",
            "UiDisposeReleasesPanelLeasesSynchronously",
            "UiDisposalAggregatesErrorsAndReleasesEveryPanelLease",
            "PushCompletingAfterUiDisposalReleasesInstantiatedLease",
            "CloseCompletingAfterUiDisposalDoesNotReleaseTwice"
        };

        public static bool IsRunning { get; private set; }

        public static void Run()
        {
            IsRunning = true;
            _ = RunAsync();
        }

        private static async Task RunAsync()
        {
            var testTypes = new[]
            {
                typeof(UIArchitectureTests),
                typeof(UIProductionHardeningTests),
                typeof(InfrastructureLifecycleTests)
            };
            var passed = 0;
            var failed = 0;

            foreach (var testType in testTypes)
            {
                var instance = Activator.CreateInstance(testType)!;
                foreach (var setup in testType.GetMethods().Where(method => method.GetCustomAttribute<OneTimeSetUpAttribute>() != null))
                    setup.Invoke(instance, null);

                var methods = testType.GetMethods()
                    .Where(method => method.GetCustomAttribute<TestAttribute>() != null)
                    .Where(method => testType != typeof(InfrastructureLifecycleTests) || InfrastructureUiTests.Contains(method.Name));
                foreach (var method in methods)
                {
                    var name = $"{testType.Name}.{method.Name}";
                    Debug.Log($"UI validation running: {name}");
                    try
                    {
                        var result = method.Invoke(instance, null);
                        if (result is Task task)
                            await task;
                        passed++;
                        Debug.Log($"UI validation passed: {name}");
                    }
                    catch (TargetInvocationException exception)
                    {
                        failed++;
                        Debug.LogError($"UI validation failed: {name}\n{exception.InnerException}");
                    }
                    catch (Exception exception)
                    {
                        failed++;
                        Debug.LogError($"UI validation failed: {name}\n{exception}");
                    }
                }
            }

            Debug.Log($"UI validation summary: {passed} passed, {failed} failed.");
            IsRunning = false;
            EditorApplication.Exit(failed == 0 ? 0 : 1);
        }
    }
}
