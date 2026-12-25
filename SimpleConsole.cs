
using System;
using System.Collections.Generic;
using UnityEngine;

#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

public class SimpleConsole : MonoBehaviour
{
    public static SimpleConsole Instance { get; private set; }

    private class ConsoleCommand
    {
        public string description;
        public Action<string[]> action;

        public ConsoleCommand(string description, Action<string[]> action)
        {
            this.description = description;
            this.action = action;
        }
    }

    private readonly Dictionary<string, ConsoleCommand> commands =
        new Dictionary<string, ConsoleCommand>(StringComparer.OrdinalIgnoreCase);

    private readonly List<string> output = new List<string>();

    private const int MaxLines = 300;
    private const string InputName = "SimpleConsoleInput";

    private bool isOpen;
    private bool focusInput;
    private string input = "";
    private Vector2 scroll;

    private GUIStyle headerStyle;
    private GUIStyle outputStyle;

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(this);
            return;
        }

        Instance = this;

        RegisterCommand("help", "Show available commands", args =>
        {
            Print("Available commands:");

            foreach (var command in commands)
                Print(command.Key + " - " + command.Value.description);
        });

        RegisterCommand("clear", "Clear the console", args =>
        {
            output.Clear();
        });

        RegisterCommand("echo", "Print a message", args =>
        {
            Print(string.Join(" ", args));
        });
    }

    private void OnEnable()
    {
        Application.logMessageReceived += HandleUnityLog;
    }

    private void OnDisable()
    {
        Application.logMessageReceived -= HandleUnityLog;
    }

    private void OnDestroy()
    {
        if (Instance == this)
            Instance = null;
    }

    private void Update()
    {
        if (ToggleKeyPressed())
        {
            isOpen = !isOpen;
            focusInput = isOpen;
        }

        if (isOpen && EscapeKeyPressed())
            isOpen = false;
    }

    private bool ToggleKeyPressed()
    {
#if ENABLE_INPUT_SYSTEM
        return Keyboard.current != null &&
               Keyboard.current.backquoteKey.wasPressedThisFrame;
#else
        return Input.GetKeyDown(KeyCode.BackQuote);
#endif
    }

    private bool EscapeKeyPressed()
    {
#if ENABLE_INPUT_SYSTEM
        return Keyboard.current != null &&
               Keyboard.current.escapeKey.wasPressedThisFrame;
#else
        return Input.GetKeyDown(KeyCode.Escape);
#endif
    }

    public void RegisterCommand(
        string commandName,
        string description,
        Action<string[]> action)
    {
        if (string.IsNullOrWhiteSpace(commandName) || action == null)
            return;

        commands[commandName.Trim()] =
            new ConsoleCommand(description, action);
    }

    public void Print(string message)
    {
        output.Add(message);

        while (output.Count > MaxLines)
            output.RemoveAt(0);

        scroll.y = float.MaxValue;
    }

    private void HandleUnityLog(
        string message,
        string stackTrace,
        LogType type)
    {
        if (type == LogType.Warning)
            Print("[WARNING] " + message);
        else if (type == LogType.Error ||
                 type == LogType.Exception ||
                 type == LogType.Assert)
            Print("[ERROR] " + message);
        else
            Print(message);
    }

    private void ExecuteCommand()
    {
        string commandLine = input.Trim();

        if (commandLine.Length == 0)
            return;

        Print("> " + commandLine);
        input = "";

        string[] parts = commandLine.Split(
            new[] { ' ' },
            StringSplitOptions.RemoveEmptyEntries
        );

        string commandName = parts[0];

        string[] args = new string[Math.Max(0, parts.Length - 1)];

        if (args.Length > 0)
            Array.Copy(parts, 1, args, 0, args.Length);

        if (!commands.TryGetValue(commandName, out ConsoleCommand command))
        {
            Print("Unknown command: " + commandName);
            Print("Type 'help' for available commands.");
            return;
        }

        try
        {
            command.action(args);
        }
        catch (Exception exception)
        {
            Print("[ERROR] " + exception.Message);
        }
    }

    private void CreateStyles()
    {
        headerStyle = new GUIStyle(GUI.skin.label);
        headerStyle.fontSize = 15;
        headerStyle.fontStyle = FontStyle.Bold;
        headerStyle.normal.textColor = new Color(0.3f, 0.85f, 1f);

        outputStyle = new GUIStyle(GUI.skin.label);
        outputStyle.fontSize = 12;
        outputStyle.wordWrap = true;
        outputStyle.normal.textColor = Color.white;
    }

    private void OnGUI()
    {
        if (!isOpen)
            return;

        if (headerStyle == null)
            CreateStyles();

        float width = Mathf.Min(720f, Screen.width - 20f);
        float height = Mathf.Min(420f, Screen.height - 20f);

        Rect panel = new Rect(10f, 10f, width, height);

        Color previousColor = GUI.color;
        GUI.color = new Color(0.035f, 0.045f, 0.065f, 0.95f);
        GUI.DrawTexture(panel, Texture2D.whiteTexture);
        GUI.color = previousColor;

        GUILayout.BeginArea(new Rect(
            panel.x + 12f,
            panel.y + 10f,
            panel.width - 24f,
            panel.height - 20f
        ));

        GUILayout.BeginHorizontal();
        GUILayout.Label("DEBUG CONSOLE", headerStyle);
        GUILayout.FlexibleSpace();
        GUILayout.Label("~ to toggle  |  ESC to close");
        GUILayout.EndHorizontal();

        GUILayout.Space(8f);

        scroll = GUILayout.BeginScrollView(
            scroll,
            GUILayout.Height(panel.height - 95f)
        );

        foreach (string line in output)
            GUILayout.Label(line, outputStyle);

        GUILayout.EndScrollView();

        GUILayout.Space(5f);

        GUILayout.BeginHorizontal();

        GUILayout.Label(">", GUILayout.Width(18f));

        GUI.SetNextControlName(InputName);
        input = GUILayout.TextField(input);

        if (focusInput)
        {
            GUI.FocusControl(InputName);
            focusInput = false;
        }

        if (GUILayout.Button("Run", GUILayout.Width(60f)))
            ExecuteCommand();

        GUILayout.EndHorizontal();

        GUILayout.EndArea();

        if (Event.current.type == EventType.KeyDown &&
            (Event.current.keyCode == KeyCode.Return ||
             Event.current.keyCode == KeyCode.KeypadEnter) &&
            GUI.GetNameOfFocusedControl() == InputName)
        {
            ExecuteCommand();
            Event.current.Use();
        }
    }
}