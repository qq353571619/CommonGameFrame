#nullable enable

using System;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;

namespace Frame.Tests
{
    public static class ResourceUpdateValidationRunner
    {
        [MenuItem("Tools/Common Frame/Run Resource Update Direct Probe")]
        public static void Run()
        {
            _ = RunAsync();
        }

        private static async Task RunAsync()
        {
            var passed = 0;
            var failed = 0;
            var cases = typeof(ResourceUpdateTests).GetMethods()
                .SelectMany(method => method.GetCustomAttributes<TestCaseAttribute>()
                    .Select(testCase => (Method: method, Arguments: testCase.Arguments, Name: method.Name + "(" + string.Join(",", testCase.Arguments) + ")"))
                    .Concat(method.GetCustomAttribute<TestAttribute>() != null
                        ? new[] { (Method: method, Arguments: Array.Empty<object>(), Name: method.Name) }
                        : Array.Empty<(MethodInfo Method, object[] Arguments, string Name)>()))
                .OrderBy(testCase => testCase.Name)
                .ToArray();
            var filter = Environment.GetEnvironmentVariable("CGF_RESOURCE_UPDATE_PROBE_FILTER");
            if (!string.IsNullOrWhiteSpace(filter))
                cases = cases.Where(testCase => testCase.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToArray();
            var timeoutSeconds = 60;
            var timeoutValue = Environment.GetEnvironmentVariable("CGF_RESOURCE_UPDATE_PROBE_TIMEOUT_SECONDS");
            if (!string.IsNullOrWhiteSpace(timeoutValue) &&
                (!int.TryParse(timeoutValue, out timeoutSeconds) || timeoutSeconds <= 0))
            {
                Debug.LogError("CGF_RESOURCE_UPDATE_PROBE_TIMEOUT_SECONDS must be a positive integer.");
                EditorApplication.Exit(1);
                return;
            }
            if (cases.Length == 0)
            {
                Debug.LogError("Resource update direct probe matched no test cases.");
                EditorApplication.Exit(1);
                return;
            }

            foreach (var testCase in cases)
            {
                var instance = new ResourceUpdateTests();
                var name = testCase.Name;
                var timedOut = false;
                try
                {
                    Debug.Log($"Resource update direct probe starting: {name}");
                    instance.SetUp();
                    var result = testCase.Method.Invoke(instance, testCase.Arguments);
                    if (result is Task task)
                    {
                        if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds))) != task)
                        {
                            timedOut = true;
                            failed++;
                            Debug.LogError($"Resource update direct probe timed out after {timeoutSeconds}s: {name}");
                        }
                        else
                        {
                            await task;
                        }
                    }
                    if (!timedOut)
                    {
                        passed++;
                        Debug.Log($"Resource update direct probe passed: {name}");
                    }
                }
                catch (Exception exception)
                {
                    failed++;
                    var error = exception is TargetInvocationException invocation ? invocation.InnerException : exception;
                    Debug.LogError($"Resource update direct probe failed: {name}\n{error}");
                }
                finally
                {
                    // A timed-out body may still own an in-flight load, so teardown could block forever too.
                    if (!timedOut)
                    {
                        try
                        {
                            var teardown = instance.TearDown();
                            if (await Task.WhenAny(teardown, Task.Delay(TimeSpan.FromSeconds(timeoutSeconds))) != teardown)
                            {
                                timedOut = true;
                                failed++;
                                Debug.LogError($"Resource update direct probe teardown timed out after {timeoutSeconds}s: {name}");
                            }
                            else
                            {
                                await teardown;
                            }
                        }
                        catch (Exception exception)
                        {
                            failed++;
                            Debug.LogError($"Resource update direct probe teardown failed: {name}\n{exception}");
                        }
                    }
                }
                if (timedOut)
                    break;
            }

            Debug.Log($"Resource update direct probe summary: {passed} passed, {failed} failed.");
            EditorApplication.Exit(failed == 0 ? 0 : 1);
        }
    }
}
