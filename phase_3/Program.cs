using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

// === Data Models ===
public class TaskInfo
{
    public string Id { get; set; }
    public int Cpu { get; set; }
    public int Ram { get; set; }
    public int Duration { get; set; }
    public int Deadline { get; set; }
    [JsonPropertyName("exec_cost")]
    public Dictionary<string, int> ExecCost { get; set; } = new();
}

public class ScheduledTask
{
    [JsonPropertyName("node")]
    public string Node { get; set; }
    [JsonPropertyName("start_time")]
    public int StartTime { get; set; }
}

public class Event
{
    [JsonPropertyName("type")]
    public string Type { get; set; }

    [JsonPropertyName("node")]
    public string Node { get; set; }

    [JsonPropertyName("time")]
    public int Time { get; set; }

    [JsonPropertyName("task")]
    public TaskInfo Task { get; set; }
}

public class InputData
{
    [JsonPropertyName("previous_schedule")]
    public Dictionary<string, ScheduledTask> PreviousSchedule { get; set; }

    [JsonPropertyName("events")]
    public List<Event> Events { get; set; }

    [JsonPropertyName("node_capacity_update")]
    public Dictionary<string, Dictionary<string, int>> NodeCapacityUpdateRaw { get; set; }

    public Dictionary<string, NodeCapacityUpdate> ParsedNodeCapacityUpdate()
    {
        var result = new Dictionary<string, NodeCapacityUpdate>();
        foreach (var nodeEntry in NodeCapacityUpdateRaw)
        {
            var timeSlots = new Dictionary<int, int>();
            foreach (var timeStr in nodeEntry.Value.Keys)
            {
                if (int.TryParse(timeStr, out int time))
                {
                    timeSlots[time] = nodeEntry.Value[timeStr];
                }
            }
            result[nodeEntry.Key] = new NodeCapacityUpdate { TimeSlots = timeSlots };
        }
        return result;
    }
}

public class NodeCapacityUpdate
{
    public Dictionary<int, int> TimeSlots { get; set; } = new();
}

public class OutputData
{
    [JsonPropertyName("updated_schedule")]
    public Dictionary<string, ScheduledTask> UpdatedSchedule { get; set; }

    [JsonPropertyName("reassigned_tasks")]
    public List<string> ReassignedTasks { get; set; }

    [JsonPropertyName("failed_tasks")]
    public List<string> FailedTasks { get; set; }

    [JsonPropertyName("total_cost")]
    public int TotalCost { get; set; }

    [JsonPropertyName("change_penalty")]
    public int ChangePenalty { get; set; }
}

// === Program Entry Point ===
class Program
{
    static void Main()
    {
        Console.WriteLine("📌 Enter JSON input (press Ctrl+Z then Enter to finish):");

        // Read all lines until Ctrl+Z
        string json = ReadInputFromConsole();

        if (string.IsNullOrWhiteSpace(json))
        {
            Console.WriteLine("❌ No input received.");
            return;
        }

        try
        {
            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var input = JsonSerializer.Deserialize<InputData>(json, options);

            if (input == null)
            {
                Console.WriteLine("❌ Failed to parse JSON input.");
                return;
            }

            var nodeCapacityUpdate = input.ParsedNodeCapacityUpdate();
            var taskInfoMap = BuildTaskInfoMap();

            // Add new tasks from events
            foreach (var e in input.Events)
            {
                if (e.Type == "new_task" && e.Task != null)
                {
                    taskInfoMap[e.Task.Id] = e.Task;
                }
            }

            // Run Phase 3
            var result = RunDynamicReallocation(
                input.PreviousSchedule,
                input.Events,
                nodeCapacityUpdate,
                taskInfoMap
            );

            // Output result
            var outputOptions = new JsonSerializerOptions { WriteIndented = true };
            string outputJson = JsonSerializer.Serialize(result, outputOptions);
            Console.WriteLine("\n✅ Output:");
            Console.WriteLine(outputJson);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"❌ Error: {ex.Message}");
        }
    }

    static string ReadInputFromConsole()
    {
        var lines = new List<string>();
        string line;

        // Read until EOF (Ctrl+Z + Enter on Windows)
        while ((line = Console.ReadLine()) != null)
        {
            lines.Add(line);
        }

        return string.Join(Environment.NewLine, lines);
    }

    static Dictionary<string, TaskInfo> BuildTaskInfoMap()
    {
        return new Dictionary<string, TaskInfo>
        {
            ["T1"] = new TaskInfo
            {
                Id = "T1",
                Cpu = 2,
                Ram = 2,
                Duration = 1,
                Deadline = 2,
                ExecCost = new Dictionary<string, int> { { "N1", 3 }, { "N2", 4 } }
            },
            ["T2"] = new TaskInfo
            {
                Id = "T2",
                Cpu = 2,
                Ram = 2,
                Duration = 1,
                Deadline = 3,
                ExecCost = new Dictionary<string, int> { { "N1", 3 }, { "N2", 1 } }
            },
            ["T3"] = new TaskInfo
            {
                Id = "T3",
                Cpu = 2,
                Ram = 1,
                Duration = 2,
                Deadline = 4,
                ExecCost = new Dictionary<string, int> { { "N1", 6 }, { "N2", 3 } }
            }
        };
    }

    static OutputData RunDynamicReallocation(
        Dictionary<string, ScheduledTask> previousSchedule,
        List<Event> events,
        Dictionary<string, NodeCapacityUpdate> nodeCapacityUpdate,
        Dictionary<string, TaskInfo> taskInfoMap)
    {
        var updatedSchedule = new Dictionary<string, ScheduledTask>();
        var reassignedTasks = new HashSet<string>();
        var failedTasks = new HashSet<string>();
        int totalCost = 0;

        // Handle node failures
        var failedNodesAtTime = new HashSet<(string Node, int Time)>();
        foreach (var e in events)
        {
            if (e.Type == "node_failure")
                failedNodesAtTime.Add((e.Node, e.Time));
        }

        foreach (var entry in previousSchedule)
        {
            string taskId = entry.Key;
            var assignment = entry.Value;

            bool failed = false;
            foreach (var (node, time) in failedNodesAtTime)
            {
                if (assignment.Node == node && assignment.StartTime >= time)
                {
                    failed = true;
                    break;
                }
            }

            if (!failed)
            {
                updatedSchedule[taskId] = assignment;
            }
            else
            {
                failedTasks.Add(taskId);
                reassignedTasks.Add(taskId);
            }
        }

        // Handle new tasks
        foreach (var e in events)
        {
            if (e.Type != "new_task") continue;
            var task = e.Task;
            if (task == null) continue;

            bool assigned = false;
            var sortedNodes = task.ExecCost.OrderBy(kvp => kvp.Value);

            foreach (var (node, _) in sortedNodes)
            {
                if (!nodeCapacityUpdate.ContainsKey(node)) continue;

                for (int t = 0; t <= task.Deadline - task.Duration; t++)
                {
                    bool fits = true;
                    for (int dt = t; dt < t + task.Duration; dt++)
                    {
                        if (!nodeCapacityUpdate[node].TimeSlots.TryGetValue(dt, out int cap) || cap < task.Cpu)
                        {
                            fits = false;
                            break;
                        }
                    }

                    if (fits)
                    {
                        updatedSchedule[task.Id] = new ScheduledTask { Node = node, StartTime = t };
                        reassignedTasks.Add(task.Id);
                        assigned = true;

                        for (int dt = t; dt < t + task.Duration; dt++)
                        {
                            nodeCapacityUpdate[node].TimeSlots[dt] -= task.Cpu;
                        }
                        break;
                    }
                }

                if (assigned) break;
            }

            if (!assigned)
            {
                failedTasks.Add(task.Id);
            }
        }

        // Total cost
        totalCost = 0;
        foreach (var entry in updatedSchedule)
        {
            if (taskInfoMap.TryGetValue(entry.Key, out var task))
            {
                totalCost += task.ExecCost.GetValueOrDefault(entry.Value.Node, 0);
            }
        }

        // Change penalty = number of reassigned tasks
        int changePenalty = reassignedTasks.Count;

        return new OutputData
        {
            UpdatedSchedule = updatedSchedule,
            ReassignedTasks = new List<string>(reassignedTasks),
            FailedTasks = new List<string>(failedTasks),
            TotalCost = totalCost,
            ChangePenalty = changePenalty
        };
    }
}